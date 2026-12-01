// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.IO;
using NeoCompose.Runtime;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using G = NeoCompose.Tests.GenericSubclassFactory;

namespace NeoCompose.Tests
{
    /// <summary>
    /// A generic subclass instantiation read from C# through its abstract base
    /// (neo-compose-dotnet#561): the CLI source fixture's cases, and the typed
    /// reads the issue reported.
    /// </summary>
    public sealed class GenericSubclassFactoryParityTests
    {
        private const string Root = "Packages/com.ryanbliss.neocompose/Tests/";
        private const string Export = Root + "generic-subclass-factory-parity-export.json";
        private const string Fixture = Root + "generic-subclass-factory-parity-fixture.json";

        public static IEnumerable<TestCaseData> Cases()
        {
            foreach (JProperty test in JObject.Parse(File.ReadAllText(Fixture))["returns"]!.Children<JProperty>())
                yield return new TestCaseData(test.Name, test.Value).SetName("GenericSubclassFactory_" + test.Name);
        }

        [TestCaseSource(nameof(Cases))]
        public void ProbeMatchesTheComposeRuntime(string name, JToken expected)
        {
            using NeoClient client = Client();
            using var project = new G.TestProjectNeo(client);
            object actual = name switch
            {
                "Fill" => G.Probe.Fill(),
                "FilledTurns" => G.Probe.FilledTurns(),
                "FilledIsInstantiation" => G.Probe.FilledIsInstantiation(),
                "TemporaryTurns" => G.Probe.TemporaryTurns(),
                _ => throw new AssertionException("Unmapped case " + name),
            };
            Assert.That(JToken.DeepEquals(JToken.FromObject(actual), expected), Is.True, $"{name}: expected {expected}, got {actual}");
        }

        [Test]
        public void BaseTypedReturnReadsTheInstantiation()
        {
            using NeoClient client = Client();
            using var project = new G.TestProjectNeo(client);
            G.Probe.Fill();

            var burn = G.Probe.Live.Get(G.StatusEffectKind.Burn);
            Assert.IsInstanceOf<G.StatusEffect<int>>(burn);
            Assert.AreEqual(4, burn!.Turns);
            Assert.IsInstanceOf<G.StatusEffect<float>>(G.Probe.Live.Get(G.StatusEffectKind.Chill));
            Assert.IsInstanceOf<G.Poison>(G.Probe.Live.Get(G.StatusEffectKind.Poison));
        }

        [Test]
        public void GenericReturnReadsTheInstantiation()
        {
            using NeoClient client = Client();
            using var project = new G.TestProjectNeo(client);
            G.Probe.Fill();

            G.StatusEffectBase? chill = G.Probe.Live.Effects.Get(G.StatusEffectKind.Chill);
            Assert.IsInstanceOf<G.StatusEffect<float>>(chill);
            Assert.AreEqual(6, chill!.Turns);
            Assert.AreEqual(6, ((G.StatusEffect<float>)G.Probe.Live.Effects.Effects[1]).Turns);
            Assert.AreEqual(2, ((G.StatusEffect<int>)G.Probe.Live.Effects.Effects[0]).Steps.Count);
        }

        [Test]
        public void TemporaryReadsTheInstantiation()
        {
            using NeoClient client = Client();
            using var project = new G.TestProjectNeo(client);

            var temporary = G.Probe.Temporary();
            Assert.IsInstanceOf<G.StatusEffect<float>>(temporary);
            Assert.AreEqual(3, temporary.Turns);
        }

        private static NeoClient Client() =>
            NeoTestSaveStack.ClientFromSchema(NeoTestExport.Read(File.ReadAllText(Export)), assumeCurrentSchema: false);
    }
}
