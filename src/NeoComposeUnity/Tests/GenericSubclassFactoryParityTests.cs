// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.IO;
using System.Linq;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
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
                "SeededTurns" => G.Probe.SeededTurns(),
                "PlainIsTimed" => G.Probe.PlainIsTimed(),
                "DeepDepth" => G.Probe.DeepDepth(),
                "PairedRight" => G.Probe.PairedRight(),
                "ListedIsInstantiation" => G.Probe.ListedIsInstantiation(),
                "PreciseTurns" => G.Probe.PreciseTurns(),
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

        [Test]
        public void AssetRowReadsTheInstantiationOnce()
        {
            using NeoClient client = Client();
            using var project = new G.TestProjectNeo(client);

            G.StatusEffectBase seeded = G.Probe.Seeded;
            Assert.IsInstanceOf<G.StatusEffect<int>>(seeded);
            Assert.AreEqual(8, seeded.Turns);
            Assert.AreSame(seeded, G.Probe.Seeded);
        }

        [Test]
        public void ScriptSubclassKeepsItsClassIdThroughACompiledConcreteParent()
        {
            var data = NeoTestExport.Read(File.ReadAllText(Export));
            const string child = "eb4d6b1d-397a-452c-b3ca-07c42852ad82";
            string parent = G.TestProjectNeo.NeoClassIdsByType[typeof(G.Poison)];
            data.classes.Add(child, new NeoSchemaClass
            {
                id = child,
                projectId = data.classes[parent].projectId,
                name = "PatchedPoison",
                extendsClassId = parent,
                schema = new(),
            });
            var member = data.members.Values.Single(item => item.name == "Seeded");
            var row = data.values[member.valueId!];
            row.classId = child;
            row.genericBindings = null;
            using var client = NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false);
            using var project = new G.TestProjectNeo(client);
            var value = G.Probe.Seeded;
            Assert.That(value, Is.TypeOf<G.Poison>());
            Assert.That(value.classId, Is.EqualTo(child));
            Assert.That(value.Turns, Is.EqualTo(8));
            Assert.That(G.Probe.Seeded, Is.SameAs(value));
        }

        [Test]
        public void ConcreteBaseReadsTheInstantiation()
        {
            using NeoClient client = Client();
            using var project = new G.TestProjectNeo(client);

            // Before #561 the base's default case wrapped it as a plain Effect.
            Assert.IsInstanceOf<G.Timed<int>>(G.Probe.Plain);
            Assert.AreEqual(5, G.Probe.Plain.Turns);
        }

        [Test]
        public void GenericParentReadsTheGenericSubclass()
        {
            using NeoClient client = Client();
            using var project = new G.TestProjectNeo(client);

            G.StatusEffect<int> deep = G.Probe.Deep;
            Assert.IsInstanceOf<G.Stacked<int>>(deep);
            Assert.AreEqual(2, ((G.Stacked<int>)deep).Depth);
        }

        [Test]
        public void TypeArgumentsKeepTheirOrder()
        {
            using NeoClient client = Client();
            using var project = new G.TestProjectNeo(client);

            var pair = (G.Pair<int, bool>)G.Probe.Paired;
            Assert.AreEqual(1, pair.Left[0]);
            Assert.AreEqual(new[] { true, false }, pair.Right);
        }

        [Test]
        public void DecimalArgumentReadsTheInstantiation()
        {
            using NeoClient client = Client();
            using var project = new G.TestProjectNeo(client);

            var precise = (G.StatusEffect<decimal>)G.Probe.Precise;
            Assert.AreEqual(11, precise.Turns);
            Assert.AreEqual(1.5m, precise.Steps[0]);
        }

        [Test]
        public void BaseReadUsesTheGeneratedCollectionArgument()
        {
            using NeoClient client = Client();
            using var project = new G.TestProjectNeo(client);

            var effect = (G.StatusEffect<NeoList<int>>)G.Probe.Listed;
            Assert.That(effect.Turns, Is.EqualTo(2));
            Assert.That(G.Probe.Listed, Is.SameAs(effect));
        }

        // Change the export after generation, without supplying a matching C# factory.
        private static TestCaseData Argument<T>(TypeBinding argument) =>
            new TestCaseData(argument, typeof(G.StatusEffect<T>));

        public static IEnumerable<TestCaseData> GeneratedArguments()
        {
            var vector = TestTypeBindings.Of(MemberKind.Vector3);
            var poison = TestTypeBindings.Class(G.TestProjectNeo.NeoClassIdsByType[typeof(G.Poison)]);
            yield return Argument<G.IReadOnlyPoison>(poison).SetName("BaseRead_ImmutableClassArgument");
            var user = TestTypeBindings.Class(G.TestProjectNeo.NeoClassIdsByType[typeof(G.User)]);
            yield return Argument<NeoList<G.IReadOnlyUser>>(TestTypeBindings.List(TestTypeBindings.Reference(user))).SetName("BaseRead_UserReferenceListArgument");
            yield return Argument<NeoList<G.User>>(TestTypeBindings.List(user)).SetName("BaseRead_UserListArgument");
            yield return Argument<NeoList<G.IReadOnlyPoison>>(TestTypeBindings.List(poison)).SetName("BaseRead_ImmutableListClassArgument");
            yield return Argument<INeoReadOnlySet<int>>(TestTypeBindings.Reference(TestTypeBindings.Set(TestTypeBindings.Of(MemberKind.Int)))).SetName("BaseRead_ReferencedSetArgument");
            yield return Argument<NeoVector3>(vector).SetName("BaseRead_VectorArgument");
            yield return Argument<NeoList<NeoVector3>>(TestTypeBindings.List(vector)).SetName("BaseRead_ListArgument");
            yield return Argument<NeoSet<NeoReadOnlyVector3>>(TestTypeBindings.Set(vector)).SetName("BaseRead_SetArgument");
            yield return Argument<NeoDictionary<NeoVector3>>(TestTypeBindings.Dictionary(TestTypeBindings.Of(MemberKind.String), vector)).SetName("BaseRead_DictionaryArgument");
        }

        [TestCaseSource(nameof(GeneratedArguments))]
        public void PatchedBaseReadsUseTheDeclaredArgumentFamily(TypeBinding argument, System.Type expected)
        {
            var data = NeoTestExport.Read(File.ReadAllText(Export));
            data.classes[G.TestProjectNeo.NeoClassIdsByType[typeof(G.Poison)]].allowedStorage = NeoMemberStorage.Immutable;
            var member = data.members.Values.Single(item => item.name == "Listed");
            var bindings = data.values[member.valueId!].genericBindings!;
            string key = bindings.Keys.Single();
            bindings[key] = argument;
            using var client = NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false);
            using var project = new G.TestProjectNeo(client);
            var id = G.TestProjectNeo.NeoAdditionalClassIds[typeof(G.StatusEffect<>)];
            var closed = TestTypeBindings.Class(id, true, (key, argument));
            Assert.That(NeoGeneratedTypesSupport.ClrTypeOf(client, closed), Is.EqualTo(expected));
            var value = G.Probe.Listed;
            Assert.That(value, Is.TypeOf(expected));
            Assert.That(G.Probe.Listed, Is.SameAs(value));
        }

        private static NeoClient Client() =>
            NeoTestSaveStack.ClientFromSchema(NeoTestExport.Read(File.ReadAllText(Export)), assumeCurrentSchema: false);
    }
}
