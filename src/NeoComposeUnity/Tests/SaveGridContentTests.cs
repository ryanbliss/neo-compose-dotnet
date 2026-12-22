// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.IO;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Tests.SaveGridContent;
using NUnit.Framework;
using UnityEngine;

namespace NeoCompose.Tests
{
    /// <summary>
    /// An immutable grid reached through a saved reference: its layer links
    /// keep their contents in the save, except the immutable rock link.
    /// </summary>
    public sealed class SaveGridContentTests
    {
        private const string ExportPath = "Packages/com.ryanbliss.neocompose/Tests/save-grid-content-export.json";
        private static readonly Vector2Int Cell = new(2, 3);
        private NeoClient client = null!;
        private TestProjectNeo project = null!;

        [SetUp]
        public void Setup()
        {
            client = NeoTestSaveStack.ClientFromSchema(NeoTestExport.Read(File.ReadAllText(ExportPath)), assumeCurrentSchema: false);
            project = new TestProjectNeo(client);
        }

        [TearDown]
        public void Cleanup()
        {
            project.Dispose();
            client.Dispose();
        }

        [Test]
        public void PlacementsNotifyAndSurviveASaveReload()
        {
            IReadOnlyFarm farm = Visit.Current;
            Assert.IsTrue(farm.IsReadOnly);
            FarmContent content = farm.SaveContent;
            int changes = 0;
            using (content.OnChanged(_ => changes++))
            {
                AssertPlaced(content.Crop.TrySpawn(Cell, new Crop()));
                AssertPlaced(content.Soil.TrySet(Cell, new Soil()));
            }
            Assert.Greater(changes, 0);
            Assert.IsInstanceOf<Crop>(farm.Content.Crop.GetObject(Cell));

            Reload();
            Assert.IsInstanceOf<Crop>(Visit.Current.Content.Crop.GetObject(Cell));
            Assert.IsInstanceOf<Soil>(Visit.Current.Content.Soil.GetTile(Cell));
        }

        [Test]
        public void ConcreteGridContentIsTheSaveContent()
        {
            var farm = (Farm)Visit.Current;

            Assert.AreEqual(NeoValueOwnership.Save, farm.Content.Primitive.WriteOwnership);
            AssertPlaced(farm.Content.Crop.TrySpawn(Cell, new Crop()));
            Assert.IsInstanceOf<Crop>(farm.SaveContent.Crop.GetObject(Cell));
        }

        [Test]
        public void ImmutableLayersStayProtected()
        {
            var farm = (Farm)Visit.Current;

            Assert.IsTrue(farm.IsReadOnly);
            Assert.IsFalse(farm.SaveContent.Rock.TrySpawn(Cell, new Crop()).Ok);
            Assert.IsNull(farm.SaveContent.Rock.GetObject(Cell));
        }

        [Test]
        public void SessionContentCannotWriteASaveLayer()
        {
            FarmContent session = FarmContent.ResolveForSession(client, Visit.Current.valueId!);

            Assert.AreEqual(NeoValueOwnership.Session, session.Primitive.WriteOwnership);
            Assert.AreEqual("tile-grid-layer-link-missing", session.Soil.TrySet<Soil>(Cell).ErrorCode);
            Assert.IsNull(Visit.Current.SaveContent.Soil.GetTile(Cell));
            AssertPlaced(Visit.Current.SaveContent.Soil.TrySet<Soil>(Cell));
        }

        private static void AssertPlaced(NeoPlacementResult result) => Assert.IsTrue(result.Ok, result.Message);

        private void Reload()
        {
            string save = client.SerializeSaveData();
            ProjectData schema = client.Synchronizer.Schema;
            Cleanup();
            client = NeoTestSaveStack.ClientFromSchema(schema, loadedSaveContent: save);
            project = new TestProjectNeo(client);
        }
    }
}
