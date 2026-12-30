// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NUnit.Framework;
using UnityEngine;

namespace NeoCompose.Tests
{
    public partial class NeoTileGridRendererTests
    {
        /// <summary>Adds the member to the object class only, so every stored object predates it.</summary>
        private static ProjectData WithRotation(ProjectData data)
        {
            data.classes[ObjectClassId].schema["Rotation"] = "object-rotation-member";
            data.members["object-rotation-member"] = new Vector3Member
            {
                id = "object-rotation-member",
                projectId = "project-a",
                name = "Rotation",
                kind = MemberKind.Vector3,
                DeclaredStorage = NeoMemberStorage.Session,
                defaultValue = new Vector3MemberValueBase { value = new NeoVector3Value { x = 0, y = 0, z = 0 } },
            };
            return data;
        }

        private static void WriteRotation(TestComposedObject obj, Vector3 degrees) =>
            NeoGeneratedTypesSupport.SetVector3(NeoGeneratedTypesSupport.AsWritable(obj.BackingNode), "Rotation", degrees);

        private static void AssertSameTurn(Quaternion expected, Quaternion actual) =>
            Assert.Less(Quaternion.Angle(expected, actual), .05f, $"Expected {expected.eulerAngles}, got {actual.eulerAngles}.");

        [Test]
        public void Render_RotationTurnsObjectsAsNestedTransformsDo([Values] bool grouped)
        {
            using var client = NeoTestSaveStack.ClientFromSchema(WithRotation(BuildSortPointProjectData()));
            var root = (TestComposedObject)SpawnAnimationTestObject(client).Info;
            var part = (TestComposedObject)SpawnAnimationTestObject(client, new Vector2Int(5, 5)).Info;
            root.RotationFromNode = part.RotationFromNode = true;
            part.Name = "Part";
            part.Position = new NeoReadOnlyVector3(1, 2, .5f);
            part.Children = new INeoWorldObjectValue[]
            {
                new TestSpriteChild { Name = "Art", Position = new(.25f, .5f, 0), Rotation = new(0, 0, 30), Size = new(2, 3, 0) },
            };
            root.Children = new INeoWorldObjectValue[] { part };
            if (grouped)
            {
                root.SortingGroup = SortingGroupOf(client, root);
                part.SortingGroup = SortingGroupOf(client, part);
                WriteSortPoint(root, new Vector2(1.25f, .4f));
                WriteSortPoint(part, new Vector2(.5f, .75f));
            }
            var go = new GameObject("Rotation");
            var expected = new GameObject("Expected");
            try
            {
                var renderer = RenderSortPointOwner(go, client, root);
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var placed));
                var art = go.GetComponentInChildren<SpriteRenderer>().transform;
                var pivot = grouped ? new Vector3(2.5f, .8f, 0) : Vector3.zero;
                Transform Node(Transform parent, Vector3 position)
                {
                    var node = new GameObject("Node").transform;
                    node.SetParent(parent, false);
                    node.localPosition = position;
                    return node;
                }
                var rootNode = Node(expected.transform, placed.transform.localPosition - pivot);
                var partNode = Node(rootNode, new Vector3(2, 4, 1));
                var artNode = Node(partNode, new Vector3(.5f, 1, 0));
                artNode.localEulerAngles = new Vector3(0, 0, 30);
                // A spriteless renderer sits at the center of its 2x3 cells.
                var center = Node(artNode, new Vector3(2, 3, 0));

                // Rows without a Rotation render upright.
                AssertSamePosition(center.position, art.position);
                AssertSameTurn(center.rotation, art.rotation);
                foreach (var (rootTurn, partTurn) in new[]
                {
                    (Vector3.zero, new Vector3(0, 0, 90)),
                    (new Vector3(0, 0, -45), new Vector3(0, 0, 90)),
                    (new Vector3(20, 180, 10), new Vector3(35, -50, 70)),
                    (Vector3.zero, Vector3.zero),
                })
                {
                    WriteRotation(root, rootTurn);
                    WriteRotation(part, partTurn);
                    rootNode.localEulerAngles = rootTurn;
                    partNode.localEulerAngles = partTurn;
                    AssertSamePosition(center.position, art.position);
                    AssertSameTurn(center.rotation, art.rotation);
                }
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var after));
                Assert.AreSame(placed, after, "Turning keeps the GameObject.");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(expected);
            }
        }

        [Test]
        public void Render_ToolTurnsAroundItsGripWhenItsPositionMakesUpForIt()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(WithRotation(BuildSortPointProjectData()));
            var root = (TestComposedObject)SpawnAnimationTestObject(client).Info;
            var tool = (TestComposedObject)SpawnAnimationTestObject(client, new Vector2Int(5, 5)).Info;
            tool.RotationFromNode = true;
            root.Children = new INeoWorldObjectValue[] { tool };
            var hand = new Vector3(1.5f, .75f, 0);
            var grip = new Vector3(.5f, .25f, 0);
            WritePosition(tool, hand - grip);
            var go = new GameObject("Grip");
            try
            {
                var renderer = RenderSortPointOwner(go, client, root);
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var placed));
                var drawn = placed.transform.GetChild(0);
                foreach (float degrees in new[] { 45f, 90f, -120f })
                {
                    var turn = Quaternion.Euler(0, 0, degrees);
                    client.BeginAnimationFrame();
                    WriteRotation(tool, new Vector3(0, 0, degrees));
                    WritePosition(tool, hand - turn * grip);
                    client.EndAnimationFrame();
                    AssertSamePosition(hand * 2, placed.transform.InverseTransformPoint(drawn.TransformPoint(grip * 2)));
                    AssertSameTurn(turn, drawn.localRotation);
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void Render_ClipPlaybackTurnsAChild()
        {
            var data = WithRotation(BuildPlacementAnimationProjectData());
            ((ObjectMemberValue)data.values["parent-child-values"]).value =
                new Dictionary<string, string> { ["Rotation"] = "parent-child-rotation-override" };
            data.values["parent-child-rotation-override"] = new Vector3MemberValue
            {
                id = "parent-child-rotation-override",
                value = new NeoVector3Value { x = 0, y = 0, z = 90 },
            };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var root = (TestComposedObject)SpawnAnimationTestObject(client).Info;
            var child = (TestComposedObject)NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                ((ArrayMemberValue)client.saveValues[((ObjectMemberValue)client.saveValues[root.valueId!]).value!["Children"]]).value![0],
                BuildClassBackedReadOnlyFactories(),
                BuildClassBackedWritableFactories())!;
            child.RotationFromNode = true;
            root.Children = new INeoWorldObjectValue[] { child };
            var go = new GameObject("Clip rotation");
            try
            {
                var renderer = RenderSortPointOwner(go, client, root);
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var placed));
                var drawn = placed.transform.GetChild(0);
                AssertSameTurn(Quaternion.identity, drawn.localRotation);
                NeoGeneratedTypesSupport.GetAnimationClip(root, "Animate").PlayOnce();
                AssertSameTurn(Quaternion.Euler(0, 0, 90), drawn.localRotation);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void Render_PositionWritesLeaveAPhysicsTurnAlone()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(WithRotation(BuildSortPointProjectData()));
            var (root, _) = BuildSortPointOwner(client, composition: false);
            root.PositionFromNode = root.RotationFromNode = true;
            var go = new GameObject("Physics turn");
            try
            {
                var renderer = RenderSortPointOwner(go, client, root);
                Assert.IsTrue(renderer.TryGetObjectRoot("object-1", out var placed));
                var spun = Quaternion.Euler(0, 0, 33);
                placed.transform.localRotation = spun;
                WritePosition(root, root.Position.Value + Vector3.right);
                LateUpdate(renderer);
                AssertSameTurn(spun, placed.transform.localRotation);
                Assert.AreEqual(Vector3.zero, root.Rotation.Value);
                WriteRotation(root, new Vector3(0, 0, 90));
                AssertSameTurn(Quaternion.Euler(0, 0, 90), placed.transform.localRotation);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void NestedPlacementTurnsWithItsAncestorsAndWritesItsMoveBack()
        {
            var data = WithRotation(BuildNestedObjectPlacementData());
            data.classes[ObjectLayerLinkClassId].schema["Rotation"] = "object-rotation-member";
            data.classes[ObjectLayerLinkClassId].schema["Enabled"] = "object-enabled-member";
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var factories = BuildClassBackedReadOnlyFactories();
            factories[ObjectClassId] = (c, n) => NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(c, n,
                () => new TestComposedObject(c, n, isReadOnly: false) { PositionFromNode = true, RotationFromNode = true });
            factories[ObjectLayerLinkClassId] = (c, n) => NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(c, n,
                () => new TestObjectLayerLink(c, n) { WorldFieldsFromNode = true, RotationFromNode = true });
            var grid = NeoReadOnlyTileGridPrimitive.Resolve(client, "town-grid", factories, BuildClassBackedWritableFactories());
            var go = new GameObject("Nested rotation");
            try
            {
                var renderer = go.AddComponent<NeoTileGridRenderer>();
                renderer.Render(new TestTileGridContent(grid, Array.Empty<IReadOnlyNeoTileLayerRuntime>(),
                    new[] { grid.BindReadOnlyObjectLayer<TestAuthoredObjectLayer>(ObjectsLayerClassId, new[] { ObjectClassId }) }));
                Assert.That(renderer.TryGetObjectRoot("door", out var door), Is.True);
                AssertSamePosition(new Vector3(16, 21, 0), door.transform.localPosition);

                // The door is 3 cells right of the part, so a quarter turn of
                // the part puts it 3 cells above. Its grid cell stays put.
                NeoGeneratedTypesSupport.SetVector3(WritableObject(client, "shop-part"), "Rotation", new Vector3(0, 0, 90));
                AssertSamePosition(new Vector3(13, 24, 0), door.transform.localPosition);
                AssertSameTurn(Quaternion.Euler(0, 0, 90), door.transform.localRotation);
                Assert.That(grid.LookupCache.ObjectRecord(ObjectsLayerClassId, "door")!.Value.Cell, Is.EqualTo(new Vector2Int(16, 21)));

                // Up on screen is the turned part's own right.
                door.transform.localPosition += Vector3.up;
                LateUpdate(renderer);
                var row = (ObjectMemberValue)client.ResolveValueRow("door")!;
                var position = ((Vector3MemberValue)client.ResolveClassChildRow(row, "Position")!).value!;
                Assert.That(position.x, Is.EqualTo(2).Within(1e-4));
                Assert.That(position.y, Is.EqualTo(0).Within(1e-4));
                AssertSamePosition(new Vector3(13, 25, 0), door.transform.localPosition);

                // The link sits 2 cells up the turned part. Turning it too
                // points its own right, and so the door, to the left.
                NeoGeneratedTypesSupport.SetVector3(WritableObject(client, "nested-objects-link"), "Rotation", new Vector3(0, 0, 90));
                AssertSamePosition(new Vector3(11, 23, 0), door.transform.localPosition);
                AssertSameTurn(Quaternion.Euler(0, 0, 180), door.transform.localRotation);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }
    }
}
