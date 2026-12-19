// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    /// <summary>
    /// A NeoScript field write (<c>obj.Position.x = 3</c>) stores its row as a
    /// leaf write unless the plan's validation walk would reach a placement
    /// from it. Those keep the plan, which validates and indexes the move. No
    /// grid is resolved here, so no built index answers for the walk.
    /// </summary>
    public partial class NeoTileGridRendererTests
    {
        [Test]
        public void ObjectReferenceReplacementIsALeafButChildrenAreNot()
        {
            var data = BuildClassBackedTileGridProjectData();
            var source = new LookupMember
            {
                id = "source-member",
                projectId = "project-a",
                name = "Source",
                kind = MemberKind.Lookup,
                declaredTypeInfo = new ClassTypeInfo { classId = ObjectClassId, type = MemberKind.Class },
            };
            data.members[source.id] = source;
            data.classes[ObjectClassId].schema["Source"] = source.id;
            ((ObjectMemberValue)data.values["shop-1"]).value!["Source"] = "shop-source";
            data.values["shop-source"] = new ArrayMemberValue { id = "shop-source", value = System.Array.Empty<string>() };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            client.RunTransaction(() =>
            {
                var plan = new NeoWritePlan(client);
                client.StageInPlaceReplacement(plan, NeoValueOwnership.Save,
                    new ArrayMemberValue { id = "shop-source", value = new[] { "shop-1" } }, source);
                Assert.IsTrue(plan.StagesOnlyLeaves);
                plan.Commit();
                CollectionAssert.AreEqual(new[] { "shop-1" }, ((ArrayMemberValue)client.ResolveValueRow("shop-source")!).value);

                var children = new NeoWritePlan(client);
                client.StageInPlaceReplacement(children, NeoValueOwnership.Save,
                    new ArrayMemberValue { id = "shop-1-children", value = System.Array.Empty<string>() },
                    data.members[data.classes[ObjectClassId].schema["Children"]]);
                Assert.IsFalse(children.StagesOnlyLeaves);
            });
        }

        [Test]
        public void PlacedObjectPositionFieldWriteKeepsThePlan()
        {
            Assert.IsFalse(CanWriteStructuredLeaf(BuildClassBackedTileGridProjectData(), "shop-1-position"));
        }

        [Test]
        public void TileCellFieldWriteKeepsThePlan()
        {
            Assert.IsFalse(CanWriteStructuredLeaf(BuildClassBackedTileGridProjectData(), "class-backed-placement-cell"));
        }

        [Test]
        public void FieldWriteUnderATileKeepsThePlan()
        {
            var data = BuildClassBackedTileGridProjectData();
            ((ObjectMemberValue)data.values["class-backed-placement"]).value!["Offset"] = "class-backed-placement-offset";
            data.values["class-backed-placement-offset"] = new Vector2MemberValue
            {
                id = "class-backed-placement-offset",
                value = new NeoVector2Value { x = 0, y = 0 },
            };

            Assert.IsFalse(CanWriteStructuredLeaf(data, "class-backed-placement-offset"));
        }

        [Test]
        public void FieldWriteInAListUnderAGridKeepsThePlan()
        {
            var data = BuildClassBackedTileGridProjectData();
            ((ArrayMemberValue)data.values["blocked-path-tiles"]).value =
                new[] { "blocked-path-placement", "blocked-path-mark" };
            data.values["blocked-path-mark"] = new Vector2MemberValue
            {
                id = "blocked-path-mark",
                value = new NeoVector2Value { x = 0, y = 0 },
            };

            Assert.IsFalse(CanWriteStructuredLeaf(data, "blocked-path-mark"));
        }

        [Test]
        public void PlacedObjectFieldOutsideItsPlacementWritesAsALeaf()
        {
            var data = BuildClassBackedTileGridProjectData();
            ((ObjectMemberValue)data.values["shop-1"]).value!["SortPoint"] = "shop-1-sort-point";
            data.values["shop-1-sort-point"] = new Vector2MemberValue
            {
                id = "shop-1-sort-point",
                value = new NeoVector2Value { x = 0, y = 0 },
            };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var next = (Vector2MemberValue)client.CloneRowForWrite(client.ResolveValueRow("shop-1-sort-point")!);
            NeoValueNode? node = null;
            long revision = client.WriteRevision;

            Assert.IsTrue(client.CanWriteStructuredLeaf(NeoValueOwnership.Save, next, ref node));
            next.value = new NeoVector2Value { x = 4, y = 0 };
            client.WriteStructuredLeaf(NeoValueOwnership.Save, next, node!);

            Assert.AreEqual(revision + 1, client.WriteRevision);
            Assert.AreEqual(4, ((Vector2MemberValue)client.ResolveValueRow("shop-1-sort-point")!).value!.x);
        }

        /// <summary>Asks before a field write of <paramref name="rowId"/>, which must change nothing.</summary>
        private static bool CanWriteStructuredLeaf(ProjectData data, string rowId)
        {
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            MemberValue next = client.CloneRowForWrite(client.ResolveValueRow(rowId)!);
            NeoValueNode? node = null;
            long revision = client.WriteRevision;
            bool admitted = client.CanWriteStructuredLeaf(NeoValueOwnership.Save, next, ref node);
            Assert.AreEqual(revision, client.WriteRevision);
            return admitted;
        }
    }
}
