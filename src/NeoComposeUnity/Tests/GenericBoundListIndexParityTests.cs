// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.IO;
using NeoCompose.Runtime;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using G = NeoCompose.Tests.GenericBoundListIndex;

namespace NeoCompose.Tests
{
    /// <summary>
    /// `@index` on `List&lt;T&gt;` where `T extends StatusEffectBase`: the CLI
    /// source fixture's cases, and the generated index over `T` on a closed
    /// `StatusEffects&lt;Burn&gt;`.
    /// </summary>
    public sealed class GenericBoundListIndexParityTests
    {
        private const string Root = "Packages/com.ryanbliss.neocompose/Tests/";
        private const string Export = Root + "generic-bound-list-index-parity-export.json";
        private const string Fixture = Root + "generic-bound-list-index-parity-fixture.json";

        public static IEnumerable<TestCaseData> Cases()
        {
            foreach (JProperty test in JObject.Parse(File.ReadAllText(Fixture))["returns"]!.Children<JProperty>())
                yield return new TestCaseData(test.Name, test.Value).SetName("GenericBoundIndex_" + test.Name);
        }

        [TestCaseSource(nameof(Cases))]
        public void ProbeMatchesTheComposeRuntime(string name, JToken expected)
        {
            using NeoClient client = Client();
            using var project = new G.TestProjectNeo(client);
            object actual = name switch
            {
                "ClosedLookup" => G.Probe.ClosedLookup(),
                "MissingKey" => G.Probe.MissingKey(),
                "RekeyedLookup" => G.Probe.RekeyedLookup(),
                "MixedLookup" => G.Probe.MixedLookup(),
                "SetReplaces" => G.Probe.SetReplaces(),
                "StoredSetReplaces" => G.Probe.StoredSetReplaces(),
                "StoredUnorderedSetReplaces" => G.Probe.StoredUnorderedSetReplaces(),
                "StoredIndexedEntryPosition" => G.Probe.StoredIndexedEntryPosition(),
                "StoredUnorderedIndexedEntryContained" => G.Probe.StoredUnorderedIndexedEntryContained(),
                "StoredRemoveAbsent" => G.Probe.StoredRemoveAbsent(),
                "TemporaryIsT" => G.Probe.TemporaryIsT(),
                "StoredIsNotT" => G.Probe.StoredIsNotT(),
                "SameSet" => G.Probe.SameSet(),
                "WrongSet" => G.Probe.WrongSet(),
                "StoredUnorderedGeneric" => G.Probe.StoredUnorderedGeneric(),
                "EnumKeys" => G.Probe.EnumKeys(),
                "MutateEnumKey" => G.Probe.MutateEnumKey(),
                _ => throw new AssertionException("Unmapped case " + name),
            };
            Assert.That(JToken.DeepEquals(JToken.FromObject(actual), expected), Is.True, $"{name}: expected {expected}, got {actual}");
        }

        [Test]
        public void GeneratedIndexReturnsTheClosedEntryTypeAndFollowsRekeys()
        {
            using NeoClient client = Client();
            using var project = new G.TestProjectNeo(client);
            G.StatusEffects<G.Burn> effects = G.Probe.Live;
            effects.Effects.Add(new G.Burn(Kind: G.StatusEffectKind.Burn, Heat: 5));
            effects.Effects.Add(new G.Burn(Kind: G.StatusEffectKind.Chill, Heat: 1));
            NeoUniqueListIndex<G.StatusEffectKind, G.Burn> kind = effects.Effects.Index.Kind;

            G.Burn burn = kind[G.StatusEffectKind.Burn]!;
            Assert.AreEqual(5, burn.Heat);
            Assert.IsNull(kind[G.StatusEffectKind.Poison]);

            burn.Kind = G.StatusEffectKind.Poison;
            Assert.IsNull(kind[G.StatusEffectKind.Burn]);
            Assert.AreEqual(5, kind[G.StatusEffectKind.Poison]!.Heat);
            Assert.AreEqual(5, effects.Get(G.StatusEffectKind.Poison).Heat);
        }

        [Test]
        public void AddingAnExistingEnumKeyPreservesTheStoredValue()
        {
            using NeoClient client = Client();
            using var project = new G.TestProjectNeo(client);
            var error = Assert.Catch<NSGetterRuntimeError>(G.Probe.AddHeldEnumKey)!;
            string expected = (string)JObject.Parse(File.ReadAllText(Fixture))["refuses"]!["AddHeldEnumKey"]!;
            StringAssert.Contains(expected, error.Message);
            Assert.AreEqual(1, G.Probe.ByKind[G.StatusEffectKind.Burn]);
        }

        private static NeoClient Client() =>
            NeoTestSaveStack.ClientFromSchema(NeoTestExport.Read(File.ReadAllText(Export)), assumeCurrentSchema: false);
    }
}
