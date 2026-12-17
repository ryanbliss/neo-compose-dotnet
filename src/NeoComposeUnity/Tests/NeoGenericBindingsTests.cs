// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using NUnit.Framework;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Tests
{
    /// <summary>
    /// specs/class-generics.md §9: the lazy
    /// <see cref="NeoGenericBinding{T}"/> codec layer generated open classes
    /// resolve per instance (<c>NeoGenericBindings.Resolve&lt;T&gt;(client,
    /// node)</c>, cached in a field). Uses the shared
    /// <see cref="NeoGenericTestFixture"/> hierarchy — DamageCard closes
    /// <c>T = Float(required, default 3.5)</c>; StringCard closes
    /// <c>T = String(optional, literal)</c>.
    /// </summary>
    public class NeoGenericBindingsTests
    {
        private static NeoClient LoadClient()
        {
            return NeoTestSaveStack.ClientFromSchema(NeoGenericTestFixture.BuildProjectData());
        }

        private enum ProjectOption
        {
            First
        }

        [Test]
        public void EnumSetCanBeTheFirstGenericProjection()
        {
            using var client = LoadClient();
            NeoEnumOptions<ProjectOption>.Register(_ => ProjectOption.First, _ => "first");
            client.TypeArguments.Register(
                new Dictionary<System.Type, string>(),
                new Dictionary<System.Type, string> { [typeof(ProjectOption)] = "option" });

            var member = new EnumMember { kind = MemberKind.Enum, enumId = "option", Selection = NeoMemberSelectionKind.Multi };
            Assert.That(NeoGenericBindings.ResolveForMember<NeoEnumSet<ProjectOption>>(client, member), Is.Not.Null);
            Assert.That(NeoGenericBindings.ResolveForMember<NeoReadOnlyEnumSet<ProjectOption>>(client, member), Is.Not.Null);
            member.Selection = NeoMemberSelectionKind.Single;
            Assert.That(NeoGenericBindings.ResolveForMember<ProjectOption?>(client, member), Is.Not.Null);
            Assert.That(NeoScriptValueMarshaller.EnumFromOptionId(typeof(ProjectOption), "first"), Is.EqualTo(ProjectOption.First));
            Assert.That(NeoScriptValueMarshaller.EnumOptionId(ProjectOption.First), Is.EqualTo("first"));
        }

        [Test]
        public void ReadOnlyReferenceSetCanBeTheFirstProjectionOfItsTarget()
        {
            using var client = LoadClient();
            var member = new LookupMember
            {
                id = "references",
                kind = MemberKind.Lookup,
                Selection = NeoMemberSelectionKind.Multi,
                Requirement = NeoMemberRequirementKind.Required,
            };
            var lookup = new NeoMemberLookup(client, member, null);
            var codec = NeoGenericBindings.ResolveForMember<INeoReadOnlySet<NeoReference<ProjectOption>>>(client, member);
            var view = codec.Read(lookup);
            Assert.That(view, Is.TypeOf<NeoReadOnlyLookupSet<NeoReference<ProjectOption>>>());
            Assert.That(view.Count, Is.Zero);
        }

        [Test]
        public void ClientsShareCatalogIndexesButReplaceTheirOwnRegistration()
        {
            using var left = LoadClient();
            using var right = LoadClient();
            var empty = new Dictionary<System.Type, string>();
            var catalog = new NeoTypeCatalog(
                new Dictionary<System.Type, string> { [typeof(NeoGeneratedClassValue)] = "id" },
                new Dictionary<System.Type, string> { [typeof(INeoNamedValue)] = "id" }, empty);
            left.TypeArguments.Register(catalog);
            right.TypeArguments.Register(catalog);
            Assert.That(catalog.TryGetClassId(typeof(INeoNamedValue), out var id) && id == "id");
            Assert.That(left.TypeArguments.TryGetClassType("id", out var a) && a == typeof(NeoGeneratedClassValue));
            left.TypeArguments.Register(empty, empty);
            Assert.That(left.TypeArguments.TryGetClassType("id", out _), Is.False);
            Assert.That(right.TypeArguments.TryGetClassType("id", out var b) && b == typeof(NeoGeneratedClassValue));
        }

        [Test]
        public void TypeIndexesSeparateKindsAndResetOnRegistration()
        {
            using var client = LoadClient();
            var types = client.TypeArguments;
            const string id = "shared";
            var classes = new Dictionary<System.Type, string>
            {
                [typeof(INeoNamedValue)] = id,
                [typeof(NeoGeneratedClassValue)] = id,
            };
            var enums = new Dictionary<System.Type, string> { [typeof(ProjectOption)] = id };
            var interfaces = new Dictionary<System.Type, string> { [typeof(INeoNamedValue)] = id };
            types.Register(classes, enums, interfaces);
            Assert.That(types.TryGetClassType(id, out var generated) && generated == typeof(NeoGeneratedClassValue));
            Assert.That(types.TryGetEnumType(id, out var option) && option == typeof(ProjectOption));
            Assert.That(types.TryGetInterfaceType(id, out var contract) && contract == typeof(INeoNamedValue));

            var empty = new Dictionary<System.Type, string>();
            types.Register(empty, empty);
            Assert.That(types.TryGetClassType(id, out _), Is.False);
            Assert.That(types.TryGetEnumType(id, out _), Is.False);
            Assert.That(types.TryGetInterfaceType(id, out _), Is.False);
        }

        [Test]
        public void Resolve_FloatSlotDoesNotUseBindingDefault()
        {
            var client = LoadClient();
            var card = client.save.Get<NeoMemberClassWritable>("Card");
            var node = card.Get<NeoMember>("Speed");

            var codec = NeoGenericBindings.Resolve<float>(client, node);

            Assert.AreEqual(MemberKind.Float, codec.Kind);
            Assert.Throws<System.InvalidOperationException>(() => codec.Read(node));
        }

        [Test]
        public void Resolve_FloatSlot_WriteRoundTrips()
        {
            var client = LoadClient();
            var card = client.save.Get<NeoMemberClassWritable>("Card");
            var node = card.Get<NeoMember>("Speed");

            var codec = NeoGenericBindings.Resolve<float>(client, node);
            codec.Write(node, 4.25f);

            // The write binds a fresh row through the parent; re-fetch the
            // child the way a generated property getter would.
            var reboundNode = card.Get<NeoMember>("Speed");
            Assert.AreEqual(4.25f, codec.Read(reboundNode));
        }

        [Test]
        public void Resolve_NullableFloat_ReadsAndSerializes()
        {
            var client = LoadClient();
            var card = client.save.Get<NeoMemberClassWritable>("Card");
            var node = card.Get<NeoMember>("Speed");

            var codec = NeoGenericBindings.Resolve<float?>(client, node);
            Assert.IsNull(codec.Read(node));

            // The payload is the evaluator's double, widened exactly.
            var payload = codec.Serialize(0.1f);
            Assert.IsNotNull(payload);
            Assert.AreEqual((double)0.1f, payload!.value);
        }

        [Test]
        public void Resolve_StringSlot_ReadsNullForOptionalUnsetValue()
        {
            var client = LoadClient();
            var stringCard = client.save.Get<NeoMemberClassWritable>("StringCard");
            var node = stringCard.Get<NeoMember>("Speed");

            var codec = NeoGenericBindings.Resolve<string>(client, node);

            Assert.AreEqual(MemberKind.String, codec.Kind);
            Assert.IsNull(codec.Read(node));
        }

        [Test]
        public void Resolve_StringSlot_WriteRoundTrips()
        {
            var client = LoadClient();
            var stringCard = client.save.Get<NeoMemberClassWritable>("StringCard");
            var node = stringCard.Get<NeoMember>("Speed");

            var codec = NeoGenericBindings.Resolve<string>(client, node);
            codec.Write(node, "enchanted");

            var reboundNode = stringCard.Get<NeoMember>("Speed");
            Assert.AreEqual("enchanted", codec.Read(reboundNode));
        }

        [Test]
        public void Resolve_KindMismatch_ThrowsDescriptively()
        {
            var client = LoadClient();
            var card = client.save.Get<NeoMemberClassWritable>("Card");
            var node = card.Get<NeoMember>("Speed");

            var error = Assert.Throws<System.InvalidOperationException>(
                () => NeoGenericBindings.Resolve<string>(client, node))!;

            StringAssert.Contains("Speed", error.Message);
            StringAssert.Contains("float", error.Message);
            StringAssert.Contains("System.String", error.Message);
        }

        [Test]
        public void Resolve_ListSlot_ReadsWrapperAndMutatesEntries()
        {
            var client = LoadClient();
            var card = client.save.Get<NeoMemberClassWritable>("Card");
            var listNode = card.GetOrCreateCollection<NeoMemberListWritable>("Values");

            NeoGenericBindings.RegisterList<float>();
            var codec = NeoGenericBindings.Resolve<NeoList<float>>(client, listNode);
            Assert.AreEqual(MemberKind.List, codec.Kind);

            var list = codec.Read(listNode);
            list.Add(2.5f);

            Assert.AreEqual(1, list.Count);
            Assert.AreEqual(2.5f, list[0]);

            codec.Write(listNode, list);
            var rebound = card.Get<NeoMemberListWritable>("Values");
            CollectionAssert.AreEqual(new[] { 2.5f }, codec.Read(rebound));
            codec.Write(rebound, null!);
            Assert.IsNull(codec.Read(card.Get<NeoMemberListWritable>("Values")));
        }

        [Test]
        public void Resolve_EntryTypeOnCollectionNode_ResolvesEntryCodec()
        {
            // The saved-wrapper serializer hook shape: codegen resolves the
            // ENTRY codec from the stamped collection node (a new entry has
            // no child node yet) — `Resolve<TEntry>(client, collectionNode)`.
            var client = LoadClient();
            var card = client.save.Get<NeoMemberClassWritable>("Card");
            var listNode = card.GetOrCreateCollection<NeoMemberListWritable>("Values");

            var entryCodec = NeoGenericBindings.Resolve<float>(client, listNode);
            Assert.AreEqual(MemberKind.Float, entryCodec.Kind);
            var payload = entryCodec.Serialize(2.75f);
            Assert.IsNotNull(payload);
            Assert.AreEqual(2.75, payload!.value);
        }

        [Test]
        public void Resolve_EntryTypeMismatchOnCollectionNode_ThrowsDescriptively()
        {
            var client = LoadClient();
            var card = client.save.Get<NeoMemberClassWritable>("Card");
            var listNode = card.GetOrCreateCollection<NeoMemberListWritable>("Values");

            var error = Assert.Throws<System.InvalidOperationException>(
                () => NeoGenericBindings.Resolve<string>(client, listNode))!;
            StringAssert.Contains("float", error.Message);
        }
    }
}
