// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Tilemaps;

namespace NeoCompose.Tests
{
    /// <summary>Typed sprite access through the generated projection contract.</summary>
    public class NeoTileAssetFactorySpriteProjectionTests
    {
        private sealed class GeneratedTile : ReadOnlyWrapperSpriteTile, INeoTileSpriteSource
        {
            private readonly NeoReadOnlySprite preview;
            public GeneratedTile(NeoClient client, Sprite sprite) : base(client) =>
                preview = new NeoReadOnlySprite(sprite);

            public int SpriteCount => 3;
            public Sprite? ResolveTileSprite(int index) => index switch
            {
                0 => throw new System.InvalidOperationException("Unavailable during sync"),
                1 => throw new NeoCompose.Runtime.NeoScript.NSGetterRuntimeError("Computed sprite unavailable"),
                _ => NeoTileAssetFactory.PreviewSprite(preview),
            };
        }

        [Test]
        public void ResolveSprite_UsesGeneratedCandidatesAndSkipsUnavailableValues()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildProjectData());
            var sprite = MakeSprite();
            try
            {
                Assert.AreSame(sprite, NeoTileAssetFactory.ResolveSprite(new GeneratedTile(client, sprite)));
            }
            finally
            {
                DestroySprite(sprite);
            }
        }

        private sealed class UnprojectedTile : NeoGeneratedClassValue
        {
            public UnprojectedTile(NeoClient client) : base(client, client.save, TileClassId) { }
            public Sprite Sprite => throw new System.Exception("Unexpected sprite probe.");
        }

        [Test]
        public void ResolveSprite_RequiresAnExplicitProjection()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildProjectData());
            Assert.IsNull(NeoTileAssetFactory.ResolveSprite(new UnprojectedTile(client)));
        }

        [Test]
        public void ResolveSprite_PrefersHiddenDerivedProjection()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildProjectData());
            var sprite = MakeSprite();
            var baseSprite = MakeSprite();
            try
            {
                var tile = new DerivedSpriteTile(client) { Sprite = new NeoSprite(sprite) };
                ((ReadOnlyWrapperSpriteTile)tile).Sprite = new NeoReadOnlySprite(baseSprite);
                Assert.AreSame(sprite, NeoTileAssetFactory.ResolveSprite(tile));
            }
            finally
            {
                DestroySprite(sprite);
                DestroySprite(baseSprite);
            }
        }

        private sealed class DerivedSpriteTile : ReadOnlyWrapperSpriteTile, INeoTileSpriteSource
        {
            int INeoTileSpriteSource.SpriteCount => 1;
            Sprite? INeoTileSpriteSource.ResolveTileSprite(int index) => NeoTileAssetFactory.PreviewSprite(Sprite);


            public DerivedSpriteTile(NeoClient client) : base(client) { }
            public new NeoSprite? Sprite
            {
                get; set;
            }
        }

        [Test]
        public void ResolveSprite_ReadsAWrapperTypedSpriteProperty()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildProjectData());
            var sprite = MakeSprite();
            try
            {
                var tile = new WrapperSpriteTile(client) { Sprite = new NeoSprite(sprite) };

                Assert.AreSame(sprite, NeoTileAssetFactory.ResolveSprite(tile));
            }
            finally
            {
                DestroySprite(sprite);
            }
        }

        [Test]
        public void ResolveSprite_ReadsAReadOnlyWrapperTypedSpriteProperty()
        {
            // The read-only family projects NeoReadOnlySprite, which is the
            // base of NeoSprite and equally not assignable to Sprite.
            var client = NeoTestSaveStack.ClientFromSchema(BuildProjectData());
            var sprite = MakeSprite();
            try
            {
                var tile = new ReadOnlyWrapperSpriteTile(client)
                {
                    Sprite = new NeoReadOnlySprite(sprite),
                };

                Assert.AreSame(sprite, NeoTileAssetFactory.ResolveSprite(tile));
            }
            finally
            {
                DestroySprite(sprite);
            }
        }

        [Test]
        public void ResolveSprite_StillReadsANativeSpriteProperty()
        {
            var client = NeoTestSaveStack.ClientFromSchema(BuildProjectData());
            var sprite = MakeSprite();
            try
            {
                var tile = new NativeSpriteTile(client) { Sprite = sprite };

                Assert.AreSame(sprite, NeoTileAssetFactory.ResolveSprite(tile));
            }
            finally
            {
                DestroySprite(sprite);
            }
        }

        [Test]
        public void ResolveSprite_FallsBackToASuffixedWrapperProperty()
        {
            // Exercises the "*Sprite"-suffix scan rather than the exact
            // "Sprite"/"Image" lookup, so the widened type filter is proven
            // on the reflection loops too.
            var client = NeoTestSaveStack.ClientFromSchema(BuildProjectData());
            var sprite = MakeSprite();
            try
            {
                var tile = new SuffixedWrapperSpriteTile(client)
                {
                    GroundSprite = new NeoSprite(sprite),
                };

                Assert.AreSame(sprite, NeoTileAssetFactory.ResolveSprite(tile));
            }
            finally
            {
                DestroySprite(sprite);
            }
        }

        [Test]
        public void ResolveSprite_RequiredWrapperWithoutASynchronizedAssetIsNullNotAThrow()
        {
            // NeoReadOnlySprite.Resolve() throws for a required member with no
            // synchronized asset (P42 §4.2). This scan is best-effort — it
            // already tolerates properties it cannot read — so the wrapper
            // path must report "nothing here" and let the caller fall through
            // to the next candidate, exactly as a null native Sprite does.
            var client = NeoTestSaveStack.ClientFromSchema(BuildProjectData());
            var tile = new BoundRequiredSpriteTile(client);

            // The member is required, has a stored row, and no asset database
            // is present — so Resolve() itself throws.
            Assert.Throws<System.InvalidOperationException>(() => tile.Sprite.Resolve());

            Assert.IsNull(NeoTileAssetFactory.ResolveSprite(tile));
        }

        [Test]
        public void CreateTransientTileBase_BuildsATileFromAWrapperTypedProperty()
        {
            // The end-to-end shape the renderer depends on: no tile asset was
            // built at all while the scan was blind to NeoSprite, which is
            // what left GetTile null on the tilemap.
            var client = NeoTestSaveStack.ClientFromSchema(BuildProjectData());
            var sprite = MakeSprite();
            TileBase? tileBase = null;
            try
            {
                var tile = new WrapperSpriteTile(client) { Sprite = new NeoSprite(sprite) };

                tileBase = NeoTileAssetFactory.CreateTransientTileBase(tile);

                Assert.IsNotNull(tileBase);
                Assert.AreSame(sprite, ((Tile)tileBase!).sprite);
            }
            finally
            {
                if (tileBase != null)
                    Object.DestroyImmediate(tileBase);
                DestroySprite(sprite);
            }
        }

        // ------------------------------------------------------------------

        private sealed class WrapperSpriteTile : NeoGeneratedClassValue, INeoTileSpriteSource
        {
            int INeoTileSpriteSource.SpriteCount => 1;
            Sprite? INeoTileSpriteSource.ResolveTileSprite(int index) => NeoTileAssetFactory.PreviewSprite(Sprite);


            public WrapperSpriteTile(NeoClient client)
                : base(client, client.save, TileClassId) { }

            public NeoSprite? Sprite
            {
                get; set;
            }
        }

        private class ReadOnlyWrapperSpriteTile : NeoGeneratedClassValue, INeoTileSpriteSource
        {
            int INeoTileSpriteSource.SpriteCount => 1;
            Sprite? INeoTileSpriteSource.ResolveTileSprite(int index) => NeoTileAssetFactory.PreviewSprite(Sprite);


            public ReadOnlyWrapperSpriteTile(NeoClient client)
                : base(client, client.save, TileClassId) { }

            public NeoReadOnlySprite? Sprite
            {
                get; set;
            }
        }

        private sealed class NativeSpriteTile : NeoGeneratedClassValue, INeoTileSpriteSource
        {
            int INeoTileSpriteSource.SpriteCount => 1;
            Sprite? INeoTileSpriteSource.ResolveTileSprite(int index) => NeoTileAssetFactory.PreviewSprite(Sprite);


            public NativeSpriteTile(NeoClient client)
                : base(client, client.save, TileClassId) { }

            public Sprite? Sprite
            {
                get; set;
            }
        }

        private sealed class SuffixedWrapperSpriteTile : NeoGeneratedClassValue, INeoTileSpriteSource
        {
            int INeoTileSpriteSource.SpriteCount => 1;
            Sprite? INeoTileSpriteSource.ResolveTileSprite(int index) => NeoTileAssetFactory.PreviewSprite(GroundSprite);


            public SuffixedWrapperSpriteTile(NeoClient client)
                : base(client, client.save, TileClassId) { }

            public NeoSprite? GroundSprite
            {
                get; set;
            }
        }

        private sealed class BoundRequiredSpriteTile : NeoGeneratedClassValue, INeoTileSpriteSource
        {
            int INeoTileSpriteSource.SpriteCount => 1;
            Sprite? INeoTileSpriteSource.ResolveTileSprite(int index) => NeoTileAssetFactory.PreviewSprite(Sprite);


            public BoundRequiredSpriteTile(NeoClient client)
                : base(client, client.save, TileClassId)
            {
                Sprite = new NeoSprite(
                    client.save.Get<NeoMemberSpriteWritable>("Portrait"));
            }

            public NeoSprite Sprite
            {
                get;
            }
        }

        // ------------------------------------------------------------------
        // Fixture.
        // ------------------------------------------------------------------

        private const string TileClassId = "tile-class";

        private static Sprite MakeSprite()
        {
            var texture = new Texture2D(4, 4);
            return Sprite.Create(texture, new Rect(0f, 0f, 4f, 4f), new Vector2(0.5f, 0.5f));
        }

        private static void DestroySprite(Sprite sprite)
        {
            var texture = sprite.texture;
            Object.DestroyImmediate(sprite);
            if (texture != null)
                Object.DestroyImmediate(texture);
        }

        private static ProjectData BuildProjectData()
        {
            var rootClass = new NeoSchemaClass
            {
                id = "root-class",
                projectId = "project-a",
                name = "Root",
                schema = new Dictionary<string, string>(),
            };
            var saveRootClass = new NeoSchemaClass
            {
                id = "save-root-class",
                projectId = "project-a",
                name = "Save Root",
                schema = new Dictionary<string, string>
                {
                    ["Portrait"] = "portrait-member",
                },
            };

            return new ProjectData
            {
                project = new Project
                {
                    id = "project-a",
                    _id = "project-a",
                    name = "Tile Sprite Projection",
                    rootAssetsMemberId = "root-assets",
                    rootSaveFileMemberId = "root-save",
                    rootSessionMemberId = "root-session",
                },
                members = new Dictionary<string, NeoCompose.Runtime.Json.Member>
                {
                    ["root-assets"] = RootMember("root-assets", "root-assets-value", rootClass.id),
                    ["root-save"] = RootMember("root-save", "root-save-value", saveRootClass.id),
                    ["root-session"] = RootMember("root-session", "root-session-value", rootClass.id),
                    ["portrait-member"] = new SpriteMember
                    {
                        id = "portrait-member",
                        projectId = "project-a",
                        name = "Portrait",
                        kind = MemberKind.Sprite,
                        Requirement = NeoMemberRequirementKind.Required,
                    },
                },
                values = new Dictionary<string, MemberValue>
                {
                    ["root-assets-value"] = ObjectValue("root-assets-value", rootClass.id, new()),
                    ["root-save-value"] = ObjectValue(
                        "root-save-value",
                        saveRootClass.id,
                        new Dictionary<string, string> { ["Portrait"] = "portrait-value" }),
                    ["root-session-value"] = ObjectValue("root-session-value", rootClass.id, new()),
                    ["portrait-value"] = new SpriteMemberValue
                    {
                        id = "portrait-value",
                        value = new SpriteValue { fileId = "file-a", sliceIndex = 3 },
                    },
                },
                classes = new Dictionary<string, NeoSchemaClass>
                {
                    [rootClass.id] = rootClass,
                    [saveRootClass.id] = saveRootClass,
                },
                enums = new Dictionary<string, NeoCompose.Runtime.Json.Enum>(),
            }.WithUserRoot();
        }

        private static ClassMember RootMember(string id, string valueId, string classId)
        {
            return new ClassMember
            {
                id = id,
                projectId = "project-a",
                name = id,
                kind = MemberKind.Class,
                Requirement = NeoMemberRequirementKind.Required,
                valueId = valueId,
                DeclaredClassId = classId,
            };
        }

        private static ObjectMemberValue ObjectValue(
            string id,
            string classId,
            Dictionary<string, string> record)
        {
            return new ObjectMemberValue
            {
                id = id,
                classId = classId,
                value = record,
            };
        }
    }
}
