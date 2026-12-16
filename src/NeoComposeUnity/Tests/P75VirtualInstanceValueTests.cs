// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using JsonMember = NeoCompose.Runtime.Json.Member;

namespace NeoCompose.Tests
{
    public partial class P75VirtualInstanceValueTests
    {
        [Test]
        public void RequiredOverrideReplaysInheritedNullDefaultBeforeStoredValue()
        {
            ProjectData data = BuildRequiredOverrideWithNullDefault();
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var thing = client.save.Get<NeoMemberClassWritable>("Thing");
            Assert.That(thing.Get<NeoMemberIntWritable>("Count").value!.value, Is.EqualTo(17));
            thing.Get<NeoMemberIntWritable>("Count").Set(23);
            string saved = client.SerializeSaveData();
            using var reloaded = NeoTestSaveStack.ClientFromSchema(
                BuildRequiredOverrideWithNullDefault(), loadedSaveContent: saved);
            Assert.That(reloaded.save.Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberIntWritable>("Count").value!.value, Is.EqualTo(23));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RequiredOverrideValidatesNullAfterCallSiteFields(bool supplyValue)
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildRequiredOverrideWithNullDefault());
            NeoGeneratedConstructorValue[] fields = supplyValue
                ? new[] { new NeoGeneratedConstructorValue("Count", "thing-count", 31) }
                : Array.Empty<NeoGeneratedConstructorValue>();
            if (supplyValue)
            {
                var constructed = NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                    client, "thing-class", null, Array.Empty<NeoDeclaredConstructorArgument>(), fields);
                Assert.That(constructed.Get<NeoMemberIntWritable>("Count").value!.value, Is.EqualTo(31));
            }
            else
            {
                var error = Assert.Throws<InvalidOperationException>(() =>
                    NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                        client, "thing-class", null, Array.Empty<NeoDeclaredConstructorArgument>(), fields));
                Assert.That(error!.Message, Does.Contain("Count").And.Contain("null"));
            }
        }

        private static ProjectData BuildRequiredOverrideWithNullDefault()
        {
            ProjectData data = BuildProjectData();
            data.classes["base-thing"] = SchemaClass("base-thing", "BaseThing", NeoMemberStorage.Save);
            data.classes["base-thing"].schema["Count"] = "base-count";
            data.classes["thing-class"].extendsClassId = "base-thing";
            data.members["base-count"] = new IntMember
            {
                id = "base-count",
                projectId = "p75-project",
                name = "Count",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Optional,
                defaultValue = new NumberMemberValueBase { value = null },
            };
            var count = (IntMember)data.members["thing-count"];
            count.extendsMemberId = "base-count";
            count.defaultValue = null;
            ((ObjectMemberValue)data.values["thing-instance"]).value!["Count"] = "stored-count";
            data.values["stored-count"] = new NumberMemberValue { id = "stored-count", value = 17 };
            return data;
        }

        [Test]
        public void InlineDefaultListenersRemapTheirOwnerAndInternalReceiverWithoutSaveMetadata()
        {
            ProjectData data = BuildProjectData();
            AddCountListenerHandler(data);
            string template = NeoClient.DerivedMemberValueId("thing-member");
            ((ClassMember)data.members["thing-member"]).defaultValue = new ObjectMemberValueBase
            {
                classId = "thing-class",
                value = new Dictionary<string, string>(),
                changeListeners = new NeoChangeListenerMap
                {
                    [template] = new Dictionary<string, NeoDelegateValue[]>
                    {
                        ["thing-count"] = new[] { new NeoDelegateValue { memberId = "count-handler", valueId = template } },
                    },
                },
            };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var heard = new List<double>();
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                ["count-handler"] = (_, _, args, _) => { heard.Add(Convert.ToDouble(args[0])); return null; },
            });
            Assert.That(client.SerializeSaveData(), Does.Not.Contain("changeListeners"));
            client.save.Get<NeoMemberClassWritable>("Thing").Get<NeoMemberIntWritable>("Count").Set(12);
            CollectionAssert.AreEqual(new[] { 12d }, heard);
            Assert.That(client.SerializeSaveData(), Does.Not.Contain("changeListeners"));
        }

        [Test]
        public void PendingReplacementReleasesVirtualParentButOmissionStillInherits()
        {
            ProjectData data = BuildProjectData();
            ((ClassMember)data.members["thing-member"]).Storage = NeoMemberStorage.Inherit;
            data.classes["child-class"] = SchemaClass("child-class", "Child", NeoMemberStorage.Save);
            data.classes["thing-class"].schema["Child"] = "thing-child";
            data.members["thing-child"] = new ClassMember
            {
                id = "thing-child",
                projectId = "p75-project",
                name = "Renamed display label",
                kind = MemberKind.Class,
                DeclaredClassId = "child-class",
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new ObjectMemberValueBase { value = new Dictionary<string, string>() },
            };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var owner = client.save.Get<NeoMemberClassWritable>("Thing");
            var child = owner.Get<NeoMemberClassWritable>("Child");
            string oldId = child.value!.id;
            string parentId = owner.value!.id;
            var plan = new NeoWritePlan(client);
            var checkpoint = plan.Open();
            var parent = (ObjectMemberValue)client.CloneRowForWrite(owner.value!);
            parent.value ??= new Dictionary<string, string>();
            parent.value["Child"] = "replacement-child";
            plan.Set(NeoValueOwnership.Save, parent);
            plan.Set(NeoValueOwnership.Save, new ObjectMemberValue
            {
                id = "replacement-child",
                classId = "child-class",
                value = new Dictionary<string, string>(),
            });
            using (client.ReadCandidate(plan))
            {
                Assert.That(client.TryFindOwnedParent(NeoValueOwnership.Save, "replacement-child", out string? replacementParent), Is.True);
                Assert.That(replacementParent, Is.EqualTo(parentId));
                Assert.That(client.TryFindOwnedParent(NeoValueOwnership.Save, oldId, out _), Is.False);
            }
            plan.Rollback(checkpoint);
            Assert.That(client.TryFindOwnedParent(NeoValueOwnership.Save, oldId, out string? restored), Is.True);
            Assert.That(restored, Is.EqualTo(parentId));
            parent = (ObjectMemberValue)client.CloneRowForWrite(owner.value!);
            parent.value!.Remove("Child");
            plan.Set(NeoValueOwnership.Save, parent);
            using (client.ReadCandidate(plan))
            {
                Assert.That(client.TryFindOwnedParent(NeoValueOwnership.Save, oldId, out string? inherited), Is.True);
                Assert.That(inherited, Is.EqualTo(parentId));
            }
            plan.Remove(NeoValueOwnership.Save, parentId);
            using (client.ReadCandidate(plan))
            {
                Assert.That(client.TryFindOwnedParent(NeoValueOwnership.Save, oldId, out string? resetParent), Is.True);
                Assert.That(resetParent, Is.EqualTo(parentId), "Removing an overlay restores its authored default.");
            }
            // A raw unprepared recipe cannot prove that the retained alias is
            // free to adopt. The real variant API supplies candidate replay.
            parent.constructorArgs = new Dictionary<string, JToken?> { ["pending-argument"] = "pending-value" };
            plan.Set(NeoValueOwnership.Save, parent);
            using (client.ReadCandidate(plan))
                Assert.That(client.TryFindOwnedParent(NeoValueOwnership.Save, oldId, out _), Is.True);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void NestedInlineDefaultsMergeListenerMembersAndResolveImplicitOwners(bool memberWise)
        {
            ProjectData data = BuildProjectData();
            AddCountListenerHandler(data);
            ((ClassMember)data.members["thing-member"]).Storage = NeoMemberStorage.Inherit;
            data.classes["child-class"] = SchemaClass("child-class", "Child", NeoMemberStorage.Save);
            data.classes["child-class"].schema["Count"] = "thing-count";
            data.classes["child-class"].schema["Other"] = "child-other";
            data.classes["child-class"].schema["Changed"] = "count-handler";
            data.members["child-other"] = new IntMember
            {
                id = "child-other",
                projectId = "p75-project",
                name = "Other",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new NumberMemberValueBase { value = 0 },
            };
            string childTemplate = NeoClient.DerivedMemberValueId("thing-child");
            data.classes["thing-class"].schema["Child"] = "thing-child";
            data.members["thing-child"] = new ClassMember
            {
                id = "thing-child",
                projectId = "p75-project",
                name = "Child",
                kind = MemberKind.Class,
                DeclaredClassId = "child-class",
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new ObjectMemberValueBase
                {
                    value = new Dictionary<string, string>(),
                    changeListeners = ListenerMap(childTemplate, "thing-count"),
                },
            };
            string template = NeoClient.DerivedMemberValueId("thing-member");
            string implicitChild = NeoClient.VirtualValueId(template, "path:thing-child:$/{\"kind\":\"class\",\"schemaKey\":\"Child\"}");
            ((ClassMember)data.members["thing-member"]).defaultValue = new ObjectMemberValueBase
            {
                value = new Dictionary<string, string>(),
                changeListeners = ListenerMap(implicitChild, "child-other"),
                changeListenerEndpoints = new NeoChangeListenerEndpoints
                {
                    [implicitChild] = new NeoChangeListenerEndpoint { memberId = "thing-child", pathKey = "$/{\"kind\":\"class\",\"schemaKey\":\"Child\"}" },
                },
            };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var heard = new List<double>();
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                ["count-handler"] = (_, _, args, _) => { heard.Add(Convert.ToDouble(args[0])); return null; },
            });
            NeoMemberClassWritable owner = memberWise
                ? NeoGeneratedTypesSupport.CreateWritableClassValue(client, "save-root-class")
                    .Get<NeoMemberClassWritable>("Thing")
                : client.save.Get<NeoMemberClassWritable>("Thing");
            var child = owner.Get<NeoMemberClassWritable>("Child");
            if (memberWise)
            {
                Assert.That(child.ownership, Is.EqualTo(NeoValueOwnership.Session));
                Assert.That(client.TryGetValue(NeoValueOwnership.Session, owner.value!.value!["Child"], out MemberValue? actualChild), Is.True);
                Assert.That(child.value!.id, Is.EqualTo(actualChild!.id));
            }
            child.Get<NeoMemberIntWritable>("Count").Set(12);
            child.Get<NeoMemberIntWritable>("Other").Set(19);
            CollectionAssert.AreEqual(new[] { 12d, 19d }, heard);
            Assert.That(client.SerializeSaveData(), Does.Not.Contain("changeListeners"));
        }

        [TestCase(8)]
        [TestCase(16)]
        [TestCase(32)]
        public void SerializedNestedEndpointDescriptorsResolveEveryOccurrence(int depth)
        {
            ProjectData data = BuildProjectData();
            AddCountListenerHandler(data);
            string? nextMember = null;
            const string path = "$/{\"kind\":\"class\",\"schemaKey\":\"Next\"}";
            for (int level = 0; level < depth; level++)
            {
                string classId = $"nested-class-{level}";
                string memberId = $"nested-member-{level}";
                var schema = SchemaClass(classId, $"Nested{level}", NeoMemberStorage.Save);
                schema.schema["Count"] = "thing-count";
                schema.schema["Changed"] = "count-handler";
                var defaults = new ObjectMemberValueBase { value = new Dictionary<string, string>() };
                if (nextMember is not null)
                {
                    schema.schema["Next"] = nextMember;
                    Wire(defaults, memberId, nextMember);
                }
                data.classes[classId] = schema;
                data.members[memberId] = new ClassMember
                {
                    id = memberId,
                    projectId = "p75-project",
                    name = "Next",
                    kind = MemberKind.Class,
                    DeclaredClassId = classId,
                    Requirement = NeoMemberRequirementKind.Required,
                    defaultValue = defaults,
                };
                nextMember = memberId;
            }
            data.classes["thing-class"].schema["Next"] = nextMember!;
            var rootDefault = new ObjectMemberValueBase { value = new Dictionary<string, string>() };
            Wire(rootDefault, "thing-member", nextMember!);
            ((ClassMember)data.members["thing-member"]).defaultValue = rootDefault;
            data.members = JObject.FromObject(data.members).ToObject<Dictionary<string, JsonMember>>()!;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var heard = new List<double>();
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                ["count-handler"] = (_, _, args, _) => { heard.Add(Convert.ToDouble(args[0])); return null; },
            });
            var owner = client.save.Get<NeoMemberClassWritable>("Thing");
            _ = owner.value;
            for (int level = 0; level < depth; level++)
            {
                owner = owner.Get<NeoMemberClassWritable>("Next");
                owner.Get<NeoMemberIntWritable>("Count").Set(100 + level);
            }
            CollectionAssert.AreEqual(Enumerable.Range(100, depth).Select(value => (double)value), heard);
            Assert.That(client.SerializeSaveData(), Does.Not.Contain("changeListeners"));
            Assert.That(client.SerializeSaveData(), Does.Not.Contain("changeListenerEndpoints"));

            void Wire(ObjectMemberValueBase defaults, string rootMember, string childMember)
            {
                string id = NeoClient.VirtualValueId(NeoClient.DerivedMemberValueId(rootMember), $"path:{childMember}:{path}");
                defaults.changeListeners = ListenerMap(id, "thing-count");
                defaults.changeListenerEndpoints = new NeoChangeListenerEndpoints
                {
                    [id] = new NeoChangeListenerEndpoint { pathKey = path, memberId = childMember },
                };
            }
        }

        [TestCase("list", false, false)]
        [TestCase("unordered", false, false)]
        [TestCase("dictionary", false, false)]
        [TestCase("list", true, false)]
        [TestCase("unordered", true, false)]
        [TestCase("dictionary", true, false)]
        [TestCase("list", false, true)]
        [TestCase("unordered", false, true)]
        [TestCase("dictionary", false, true)]
        [TestCase("list", true, true)]
        [TestCase("unordered", true, true)]
        [TestCase("dictionary", true, true)]
        [TestCase("list", false, false, true, false)]
        [TestCase("list", false, true, true, false)]
        [TestCase("list", false, false, true, true)]
        [TestCase("list", false, true, true, true)]
        public void CollectionDefaultsProjectListenersOnEveryConstructionPath(string kind, bool storedRoot, bool memberWise, bool nested = false, bool warm = false)
        {
            ProjectData data = BuildProjectData();
            AddCountListenerHandler(data);
            ((ClassMember)data.members["thing-member"]).Storage = NeoMemberStorage.Inherit;
            data.classes["item-class"] = SchemaClass("item-class", "Item", NeoMemberStorage.Save);
            data.classes["item-class"].schema["Count"] = "thing-count";
            data.classes["item-class"].schema["Changed"] = "count-handler";
            data.members["item-member"] = new ClassMember
            {
                id = "item-member",
                projectId = "p75-project",
                name = "Item",
                kind = MemberKind.Class,
                DeclaredClassId = "item-class",
                Requirement = NeoMemberRequirementKind.Required,
            };
            data.values["authored-item"] = ObjectValue("authored-item", "item-class");
            NeoChangeListenerMap wiring = ListenerMap("authored-item", "thing-count");
            MemberValue source;
            JsonMember collection;
            if (kind == "dictionary")
            {
                var payload = new Dictionary<string, string> { ["a"] = "authored-item" };
                collection = new DictionaryMember
                {
                    id = "collection-member",
                    projectId = "p75-project",
                    name = "Items",
                    kind = MemberKind.Dictionary,
                    entryMemberId = "item-member",
                    Requirement = NeoMemberRequirementKind.Required,
                    defaultValue = new ObjectMemberValueBase { value = payload, changeListeners = storedRoot ? null : wiring },
                };
                source = new ObjectMemberValue { id = "authored-collection", value = payload };
            }
            else
            {
                string[] payload = { "authored-item" };
                collection = new ListMember
                {
                    id = "collection-member",
                    projectId = "p75-project",
                    name = "Items",
                    kind = MemberKind.List,
                    entryMemberId = "item-member",
                    Requirement = NeoMemberRequirementKind.Required,
                    ListKind = kind == "unordered" ? NeoListKind.Unordered : NeoListKind.Ordered,
                    defaultValue = new ArrayMemberValueBase { value = payload, changeListeners = storedRoot ? null : wiring },
                };
                source = new ArrayMemberValue { id = "authored-collection", value = payload };
                if (kind == "unordered" && storedRoot)
                    data.values["authored-item"].containerId = source.id;
            }
            data.members[collection.id] = collection;
            data.classes["thing-class"].schema["Items"] = collection.id;
            if (storedRoot)
            {
                source.changeListeners = wiring;
                JsonMember other = JObject.FromObject(collection).ToObject<JsonMember>()!;
                other.id = "other-collection-member";
                other.name = "Other";
                data.members[other.id] = other;
                data.classes["thing-class"].schema["Other"] = other.id;
                data.values[source.id] = source;
                ((ClassMember)data.members["thing-member"]).defaultValue = new ObjectMemberValueBase
                {
                    value = new Dictionary<string, string> { ["Items"] = source.id, ["Other"] = source.id },
                };
            }
            else
            {
                ((ClassMember)data.members["thing-member"]).defaultValue = new ObjectMemberValueBase
                {
                    value = new Dictionary<string, string>(),
                };
            }
            if (nested)
            {
                data.classes["group-class"] = SchemaClass("group-class", "Group", NeoMemberStorage.Inherit);
                data.classes["group-class"].schema["Items"] = collection.id;
                data.members["group-entry"] = new ClassMember
                {
                    id = "group-entry",
                    projectId = "p75-project",
                    name = "Group",
                    kind = MemberKind.Class,
                    DeclaredClassId = "group-class",
                    Requirement = NeoMemberRequirementKind.Required,
                };
                foreach (string id in new[] { "group-a", "group-b" })
                {
                    var group = ObjectValue(id, "group-class");
                    group.instanceConstructorId = null;
                    group.constructorArgs = new Dictionary<string, JToken?>();
                    data.values[id] = group;
                    if (warm)
                    {
                        string memberId = "warm-" + id;
                        data.members[memberId] = new ClassMember
                        {
                            id = memberId,
                            projectId = "p75-project",
                            name = memberId,
                            kind = MemberKind.Class,
                            DeclaredClassId = "group-class",
                            Requirement = NeoMemberRequirementKind.Optional,
                        };
                        data.classes["save-root-class"].schema[memberId] = memberId;
                        ((ObjectMemberValue)data.values["value-save"]).value![memberId] = id;
                    }
                }
                data.members["groups"] = new ListMember
                {
                    id = "groups",
                    projectId = "p75-project",
                    name = "Groups",
                    kind = MemberKind.List,
                    entryMemberId = "group-entry",
                    Requirement = NeoMemberRequirementKind.Required,
                    ListKind = NeoListKind.Ordered,
                    defaultValue = new ArrayMemberValueBase { value = new[] { "group-a", "group-b" } },
                };
                data.classes["thing-class"].schema.Remove("Items");
                data.classes["thing-class"].schema["Groups"] = "groups";
            }
            data.values = JObject.FromObject(data.values).ToObject<Dictionary<string, MemberValue>>()!;
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            if (warm)
                foreach (string id in new[] { "group-a", "group-b" })
                    Assert.That(client.save.Get<NeoMemberClassWritable>("warm-" + id).Get<NeoMemberListWritable>("Items").Count, Is.EqualTo(1));
            var heard = new List<double>();
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                ["count-handler"] = (_, _, args, _) => { heard.Add(Convert.ToDouble(args[0])); return null; },
            });
            var owner = memberWise
                ? NeoGeneratedTypesSupport.CreateWritableClassValue(client, "save-root-class").Get<NeoMemberClassWritable>("Thing")
                : client.save.Get<NeoMemberClassWritable>("Thing");
            if (nested)
            {
                var groups = owner.Get<NeoMemberListWritable>("Groups");
                var destinationIds = new HashSet<string>();
                for (int i = 0; i < 2; i++)
                {
                    var group = (NeoMemberClassWritable)groups[i];
                    var sample = (NeoMemberClassWritable)group.Get<NeoMemberListWritable>("Items")[0];
                    Assert.That(destinationIds.Add(sample.value!.id), Is.True);
                    sample.Get<NeoMemberIntWritable>("Count").Set(27 + i);
                }
                CollectionAssert.AreEqual(new[] { 27d, 28d }, heard);
                Assert.That(client.SerializeSaveData(), Does.Not.Contain("changeListeners"));
                return;
            }
            var item = kind == "dictionary"
                ? (NeoMemberClassWritable)owner.Get<NeoMemberDictionaryWritable>("Items")["a"]
                : (NeoMemberClassWritable)owner.Get<NeoMemberListWritable>("Items")[0];
            item.Get<NeoMemberIntWritable>("Count").Set(27);
            if (storedRoot)
            {
                var second = kind == "dictionary"
                    ? (NeoMemberClassWritable)owner.Get<NeoMemberDictionaryWritable>("Other")["a"]
                    : (NeoMemberClassWritable)owner.Get<NeoMemberListWritable>("Other")[0];
                Assert.That(second.value!.id, Is.Not.EqualTo(item.value!.id));
                second.Get<NeoMemberIntWritable>("Count").Set(28);
            }
            CollectionAssert.AreEqual(storedRoot ? new[] { 27d, 28d } : new[] { 27d }, heard);
            Assert.That(client.SerializeSaveData(), Does.Not.Contain("changeListeners"));
        }

        [TestCase("class", false, false, false, null)]
        [TestCase("list", false, false, false, null)]
        [TestCase("dictionary", false, false, false, null)]
        [TestCase("class", true, false, false, null)]
        [TestCase("list", true, false, false, null)]
        [TestCase("dictionary", true, false, false, null)]
        [TestCase("class", false, true, false, null)]
        [TestCase("list", false, true, false, null)]
        [TestCase("dictionary", false, true, false, null)]
        [TestCase("class", true, true, false, null)]
        [TestCase("list", true, true, false, null)]
        [TestCase("dictionary", true, true, false, null)]
        [TestCase("class", false, false, true, null)]
        [TestCase("list", false, false, true, null)]
        [TestCase("dictionary", false, false, true, null)]
        [TestCase("class", true, true, true, null)]
        [TestCase("list", true, true, true, null)]
        [TestCase("dictionary", true, true, true, null)]
        [TestCase("class", false, false, false, "replace")]
        [TestCase("class", false, true, false, "replace")]
        [TestCase("class", false, false, false, "suppress")]
        [TestCase("class", false, true, false, "suppress")]
        [TestCase("class", false, false, false, "null")]
        [TestCase("class", false, true, false, "null")]
        [TestCase("list", false, false, false, "null")]
        [TestCase("list", false, true, false, "null")]
        [TestCase("dictionary", false, false, false, "null")]
        [TestCase("dictionary", false, true, false, "null")]
        [TestCase("class", false, false, false, "outer-remove")]
        public void InitializerProductsProjectTheirOwnAuthoredListenerMetadata(string kind, bool stored, bool memberWise, bool existing, string? productEdit)
        {
            ProjectData data = BuildProjectData();
            AddCountListenerHandler(data);
            ((ClassMember)data.members["thing-member"]).Storage = NeoMemberStorage.Inherit;
            data.classes["item-class"] = SchemaClass("item-class", "Item", NeoMemberStorage.Save);
            data.classes["item-class"].schema["Count"] = "thing-count";
            data.classes["item-class"].schema["Changed"] = "count-handler";
            data.members["item-entry"] = new ClassMember
            {
                id = "item-entry",
                name = "Item",
                projectId = "p75-project",
                kind = MemberKind.Class,
                DeclaredClassId = "item-class",
                Requirement = NeoMemberRequirementKind.Required,
            };
            Pointer item = new FunctionPointer
            {
                type = PointerKind.Function,
                function = new ClassConstructorFunction
                {
                    type = FunctionKind.ClassConstructor,
                    info = new FunctionClassConstructorInfo
                    {
                        schemaClassInfo = ClassType("item-class"),
                        fields = Array.Empty<FunctionClassConstructorField>(),
                    },
                },
            };
            if (productEdit == "replace" || productEdit == "suppress")
            {
                var handler = JObject.FromObject(data.members["count-handler"]).ToObject<FunctionMember>()!;
                handler.id = "product-handler";
                handler.name = "ProductChanged";
                data.members[handler.id] = handler;
                data.classes["item-class"].schema["ProductChanged"] = handler.id;
                var add = (AddChangeListenerInstruction)CountSubscription();
                ((MemberTargetPointer)add.listener).memberId = handler.id;
                var instructions = new List<Instruction> { add };
                if (productEdit == "suppress")
                    instructions.Add(new RemoveChangeListenerInstruction
                    {
                        type = InstructionKind.RemoveChangeListener,
                        target = add.target,
                        listener = add.listener,
                    });
                data.classes["item-class"].constructorIds = new[] { "product-ctor" };
                data.constructors["product-ctor"] = new ConstructorRecord
                {
                    id = "product-ctor",
                    classId = "item-class",
                    projectId = "p75-project",
                    argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                    action = new FunctionWithReturnType
                    {
                        compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                        parameters = new[] { ConstructorVariable("__this__", ClassType("item-class")), ConstructorVariable("__root__", ClassType("__root__")) },
                        typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                        instructions = instructions.ToArray(),
                    },
                };
                item = new FunctionPointer
                {
                    type = PointerKind.Function,
                    function = new DeclaredConstructorFunction
                    {
                        type = FunctionKind.DeclaredConstructor,
                        info = new DeclaredConstructorInfo { constructorId = "product-ctor", schemaClassInfo = ClassType("item-class"), args = Array.Empty<DeclaredConstructorArgument>(), fields = Array.Empty<FunctionClassConstructorField>() },
                    },
                };
            }
            TypeInfo type = kind == "class" ? ClassType("item-class") : new CollectionTypeInfo
            {
                type = kind == "list" ? MemberKind.List : MemberKind.Dictionary,
                required = true,
                entryTypeInfo = ClassType("item-class"),
            };
            Pointer product = kind == "class" ? item : kind == "list"
                ? new ListLiteralPointer { type = PointerKind.ListLiteral, typeInfo = (CollectionTypeInfo)type, entries = new[] { item } }
                : new DictLiteralPointer
                {
                    type = PointerKind.DictLiteral,
                    typeInfo = (CollectionTypeInfo)type,
                    entries = new[] { new DictLiteralPair { key = StringLiteral("a"), value = item } }
                };
            if (existing)
            {
                data.classes["item-class"].allowedStorage = NeoMemberStorage.Inherit;
                JsonMember sourceMember = kind == "class"
                    ? new ClassMember { kind = MemberKind.Class, DeclaredClassId = "item-class" }
                    : kind == "list"
                        ? new ListMember { kind = MemberKind.List, entryMemberId = "item-entry", ListKind = NeoListKind.Ordered }
                        : new DictionaryMember { kind = MemberKind.Dictionary, entryMemberId = "item-entry" };
                sourceMember.id = "source-member";
                sourceMember.name = "Source";
                sourceMember.projectId = "p75-project";
                sourceMember.Requirement = NeoMemberRequirementKind.Required;
                sourceMember.Storage = NeoMemberStorage.Immutable;
                data.members[sourceMember.id] = sourceMember;
                data.classes["assets-root-class"].schema["Source"] = sourceMember.id;
                var sourceItem = ObjectValue("source-item", "item-class", new Dictionary<string, string> { ["Count"] = "source-count" });
                data.values[sourceItem.id] = sourceItem;
                data.values["source-count"] = new NumberMemberValue { id = "source-count", value = 5 };
                MemberValue sourceRoot = kind == "class" ? sourceItem : kind == "list"
                    ? new ArrayMemberValue { id = "source-list", value = new[] { sourceItem.id } }
                    : new ObjectMemberValue { id = "source-dictionary", value = new Dictionary<string, string> { ["a"] = sourceItem.id } };
                data.values[sourceRoot.id] = sourceRoot;
                ((ObjectMemberValue)data.values["value-assets"]).value!["Source"] = sourceRoot.id;
                product = PointerKeyOf(PointerKeyOf(RootPointer(), "Assets"), "Source");
            }
            if (productEdit == "null")
            {
                type.required = false;
                product = new ValuePointer
                {
                    type = PointerKind.Value,
                    value = new Value { typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = false }, value = null }
                };
            }
            var init = new InitializerBody
            {
                code = "fixture",
                compiled = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[] { ConstructorVariable("__root__", ClassType("__root__")) },
                    typeInfo = type,
                    instructions = new Instruction[] { new ReturnInstruction { type = InstructionKind.Return, pointer = product } },
                },
            };
            string template = stored ? "stored-init" : NeoClient.DerivedMemberValueId("computed");
            string path = kind == "list" ? "$/{\"kind\":\"list\",\"index\":0}" : "$/{\"kind\":\"dictionary\",\"key\":\"a\"}";
            string owner = kind == "class" ? template : NeoClient.VirtualValueId(template, $"path:item-entry:{path}");
            MemberValueBase defaults = kind == "list" ? new ArrayMemberValueBase() : new ObjectMemberValueBase();
            defaults.init = init;
            defaults.changeListeners = ListenerMap(existing ? "source-item" : owner, "thing-count");
            if (!existing && kind != "class")
                defaults.changeListenerEndpoints = new NeoChangeListenerEndpoints
                {
                    [owner] = new NeoChangeListenerEndpoint { memberId = "item-entry", pathKey = path },
                };
            JsonMember placement = kind == "class"
                ? new ClassMember { kind = MemberKind.Class, DeclaredClassId = "item-class", defaultValue = (ObjectMemberValueBase)defaults }
                : kind == "list"
                    ? new ListMember { kind = MemberKind.List, entryMemberId = "item-entry", ListKind = NeoListKind.Ordered, defaultValue = (ArrayMemberValueBase)defaults }
                    : new DictionaryMember { kind = MemberKind.Dictionary, entryMemberId = "item-entry", defaultValue = (ObjectMemberValueBase)defaults };
            placement.id = "computed";
            placement.name = "Computed";
            placement.projectId = "p75-project";
            placement.Requirement = productEdit == "null" ? NeoMemberRequirementKind.Optional : NeoMemberRequirementKind.Required;
            data.members[placement.id] = placement;
            data.classes["thing-class"].schema["Computed"] = placement.id;
            var thingDefault = new ObjectMemberValueBase { value = new Dictionary<string, string>() };
            ((ClassMember)data.members["thing-member"]).defaultValue = thingDefault;
            if (stored)
            {
                MemberValue source = kind == "list" ? new ArrayMemberValue() : new ObjectMemberValue();
                source.id = template;
                source.init = init;
                source.changeListeners = defaults.changeListeners;
                source.changeListenerEndpoints = defaults.changeListenerEndpoints;
                // The stored initializer has wiring even though its declaration doesn't.
                defaults.changeListeners = null;
                defaults.changeListenerEndpoints = null;
                data.values[source.id] = source;
                thingDefault.value!["Computed"] = source.id;
            }
            if (productEdit == "outer-remove")
            {
                Pointer child = PointerKeyOf(new VariablePointer { type = PointerKind.Variable, variableId = "__this__" }, "Computed");
                var remove = new RemoveChangeListenerInstruction
                {
                    type = InstructionKind.RemoveChangeListener,
                    target = new ChangeListenerTarget { owner = child, memberId = "thing-count", typeInfo = IntTypeInfo(), writability = "save" },
                    listener = new MemberTargetPointer
                    {
                        type = PointerKind.MemberTarget,
                        memberId = "count-handler",
                        receiver = new CallReceiver { kind = CallReceiverKind.Instance, pointer = child }
                    },
                };
                data.classes["thing-class"].constructorIds = new[] { "outer-ctor" };
                data.constructors["outer-ctor"] = new ConstructorRecord
                {
                    id = "outer-ctor",
                    classId = "thing-class",
                    projectId = "p75-project",
                    argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                    action = new FunctionWithReturnType
                    {
                        compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                        parameters = new[] { ConstructorVariable("__this__", ClassType("thing-class")), ConstructorVariable("__root__", ClassType("__root__")) },
                        typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                        instructions = new Instruction[] { remove },
                    },
                };
                data.values["thing-instance"].instanceConstructorId = "outer-ctor";
            }
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var heard = new List<double>();
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                ["count-handler"] = (_, _, args, _) => { heard.Add(Convert.ToDouble(args[0])); return null; },
                ["product-handler"] = (_, _, args, _) => { heard.Add(2 * Convert.ToDouble(args[0])); return null; },
            });
            var root = memberWise
                ? NeoGeneratedTypesSupport.CreateWritableClassValue(client, "save-root-class").Get<NeoMemberClassWritable>("Thing")
                : client.save.Get<NeoMemberClassWritable>("Thing");
            if (productEdit == "null")
            {
                object? value = kind == "class" ? root.Get<NeoMemberClassWritable>("Computed").value?.value
                    : kind == "list" ? root.Get<NeoMemberListWritable>("Computed").value?.value
                    : root.Get<NeoMemberDictionaryWritable>("Computed").value?.value;
                Assert.That(value, Is.Null);
                Assert.That(heard, Is.Empty);
                Assert.That(client.SerializeSaveData(), Does.Not.Contain("changeListeners"));
                return;
            }
            var observed = kind == "class" ? root.Get<NeoMemberClassWritable>("Computed")
                : kind == "list" ? (NeoMemberClassWritable)root.Get<NeoMemberListWritable>("Computed")[0]
                : (NeoMemberClassWritable)root.Get<NeoMemberDictionaryWritable>("Computed")["a"];
            observed.Get<NeoMemberIntWritable>("Count").Set(43);
            double[] expected = productEdit is "suppress" or "outer-remove" ? Array.Empty<double>()
                : productEdit == "replace" ? new[] { 86d } : new[] { 43d };
            CollectionAssert.AreEqual(expected, heard);
            Assert.That(client.SerializeSaveData(), Does.Not.Contain("changeListeners"));
            if (existing)
            {
                Assert.That(observed.value!.id, Is.Not.EqualTo("source-item"));
                Assert.That(((NumberMemberValue)data.values["source-count"]).value, Is.EqualTo(5));
            }
        }

        private static NeoChangeListenerMap ListenerMap(string owner, string member) => new()
        {
            [owner] = new Dictionary<string, NeoDelegateValue[]>
            {
                [member] = new[] { new NeoDelegateValue { memberId = "count-handler", valueId = owner } },
            },
        };

        [Test]
        public void ConstructorListenersBecomeReplayDefaultsAndFailedReplayCannotPublishThem()
        {
            ProjectData data = BuildGenericConstructorProjectData();
            data.classes["thing-class"].schema["Count"] = "thing-count";
            data.members["thing-count"] = new IntMember
            {
                id = "thing-count",
                projectId = "p75-project",
                name = "Count",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new NumberMemberValueBase { value = 0 },
            };
            AddCountListenerHandler(data);
            var action = data.constructors["thing-ctor"].action!;
            Instruction subscribe = CountSubscription();
            action.instructions = new[] { subscribe };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var heard = new List<double>();
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                ["count-handler"] = (_, _, args, _) => { heard.Add(Convert.ToDouble(args[0])); return null; },
            });
            var count = client.save.Get<NeoMemberClassWritable>("Thing").Get<NeoMemberIntWritable>("Count");
            Assert.That(client.SerializeSaveData(), Does.Not.Contain("changeListeners"));
            count.Set(12);
            CollectionAssert.AreEqual(new[] { 12d }, heard);
            action.instructions = new Instruction[]
            {
                subscribe,
                new ThrowInstruction { type = InstructionKind.Throw, pointer = StringLiteral("123") },
            };
            var replay = typeof(NeoClient).GetMethod("ExpandVirtualInstanceRoot",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            Assert.Throws<System.Reflection.TargetInvocationException>(() =>
                replay.Invoke(client, new object?[] { data.values["thing-instance"], null }));
            action.instructions = new[] { subscribe };
            count.Set(13);
            CollectionAssert.AreEqual(new[] { 12d, 13d }, heard);
            Assert.That(client.SerializeSaveData(), Does.Not.Contain("changeListeners"));
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void ListenerPruningUsesTheSameBatchConstructorBaseline(bool initiallySubscribed, bool failReplay)
        {
            var data = BuildProjectData();
            AddCountListenerHandler(data);
            var argument = new FunctionArgumentTypeInfo { name = "Subscribe", type = MemberKind.Int, required = true };
            var action = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = new[]
                {
                    ConstructorVariable("__this__", ClassType("thing-class")),
                    ConstructorVariable("__root__", ClassType("save-root-class")),
                    ConstructorVariable("__arg_0__", argument),
                },
                typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                instructions = new Instruction[] { new IfInstruction
                {
                    type = InstructionKind.If,
                    branches = new[] { new ConditionalBranch
                    {
                        expression = new BooleanExpression { condition = new Condition
                        {
                            type = OperatorKind.EqualTo,
                            operand1 = new VariablePointer { type = PointerKind.Variable, variableId = "__arg_0__" },
                            operand2 = IntLiteral(1),
                        } },
                        instructions = new[] { CountSubscription() },
                    } },
                } },
            };
            data.classes["thing-class"].constructorIds = new[] { "thing-ctor" };
            data.constructors["thing-ctor"] = new ConstructorRecord
            {
                id = "thing-ctor",
                projectId = "p75-project",
                classId = "thing-class",
                argumentTypes = new[] { argument },
                action = action,
            };
            var root = (ObjectMemberValue)data.values["thing-instance"];
            root.instanceConstructorId = "thing-ctor";
            root.constructorArgs = new()
            {
                ["__arg_0__"] = initiallySubscribed ? 1 : 0
            };
            using var original = NeoTestSaveStack.ClientFromSchema(data);
            var saved = JObject.Parse(original.SerializeSaveData());
            saved["changeListeners"] = JObject.FromObject(new Dictionary<string, NeoChangeListenerMap>
            {
                ["value-save"] = new()
                {
                    ["thing-instance"] = new Dictionary<string, NeoDelegateValue[]>
                    {
                        ["thing-count"] = Array.Empty<NeoDelegateValue>()
                    }
                },
            });
            using var client = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved.ToString());
            var before = client.SerializeSaveData();
            var plan = new NeoWritePlan(client);
            var changed = JObject.FromObject(root).ToObject<ObjectMemberValue>()!;
            changed.constructorArgs!["__arg_0__"] = initiallySubscribed ? 0 : 1;
            plan.Set(NeoValueOwnership.Save, changed);
            plan.SetListenerEntry(NeoValueOwnership.Save, "value-save", "obsolete-owner",
                new Dictionary<string, NeoDelegateValue[]> { ["thing-count"] = Array.Empty<NeoDelegateValue>() });
            if (failReplay)
            {
                action.instructions = action.instructions.Concat(new Instruction[]
                {
                    new ThrowInstruction { type = InstructionKind.Throw, pointer = StringLiteral("123") },
                }).ToArray();
                Assert.Catch(() => plan.Commit());
                Assert.That(client.SerializeSaveData(), Is.EqualTo(before));
                return;
            }
            plan.Commit();
            var after = JObject.Parse(client.SerializeSaveData());
            Assert.That(after["changeListeners"]?["value-save"]?["thing-instance"]?["thing-count"] is not null,
                Is.EqualTo(!initiallySubscribed));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void OrdinaryConstructorListenersSurviveSaveAdoptionWithoutBecomingOverrides(bool failFirst)
        {
            ProjectData data = BuildProjectData();
            AddCountListenerHandler(data);
            data.classes["thing-class"].constructorIds = new[] { "count-ctor" };
            data.constructors["count-ctor"] = new ConstructorRecord
            {
                id = "count-ctor",
                projectId = "p75-project",
                classId = "thing-class",
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[]
                    {
                        ConstructorVariable("__this__", ClassType("thing-class")),
                        ConstructorVariable("__root__", ClassType("__root__")),
                    },
                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                    instructions = new[] { CountSubscription() },
                },
            };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var heard = new List<double>();
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                ["count-handler"] = (_, _, args, _) => { heard.Add(Convert.ToDouble(args[0])); return null; },
            });
            if (failFirst)
            {
                int before = client.sessionValues.Count;
                var action = data.constructors["count-ctor"].action!;
                action.instructions = new Instruction[]
                {
                    CountSubscription(),
                    new ThrowInstruction { type = InstructionKind.Throw, pointer = StringLiteral("321") },
                };
                Assert.Catch(() => NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(client, "thing-class", "count-ctor",
                    Array.Empty<NeoDeclaredConstructorArgument>()));
                Assert.That(client.sessionValues.Count, Is.EqualTo(before));
                Assert.That(heard, Is.Empty);
                action.instructions = new[] { CountSubscription() };
                var defaultsField = typeof(NeoClient).GetField("defaultChangeListeners",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                int defaultCount = ((System.Collections.IDictionary)defaultsField.GetValue(client)!).Count;
                var rejected = Assert.Throws<InvalidOperationException>(() => client.PrepareVariantApply(client.save.Get<NeoMemberClassWritable>("Thing"), _ =>
                {
                    using var pending = NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(client, "thing-class", "count-ctor",
                        Array.Empty<NeoDeclaredConstructorArgument>());
                    pending.Get<NeoMemberIntWritable>("Count").Set(7);
                    Assert.That(((System.Collections.IDictionary)defaultsField.GetValue(client)!).Count, Is.EqualTo(defaultCount),
                        "A completed nested constructor must remain private to the uncommitted variant.");
                    throw new InvalidOperationException("Reject the candidate after construction completed.");
                }));
                Assert.That(rejected!.Message, Does.Contain("Reject the candidate after construction completed."));
                Assert.That(((System.Collections.IDictionary)defaultsField.GetValue(client)!).Count, Is.EqualTo(defaultCount));
                Assert.That(client.sessionValues.Count, Is.EqualTo(before));
            }
            using var constructed = NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(client, "thing-class", "count-ctor",
                Array.Empty<NeoDeclaredConstructorArgument>());
            constructed.Get<NeoMemberIntWritable>("Count").Set(6);
            CollectionAssert.AreEqual(new[] { 6d }, heard);
            string id = constructed.value!.id;
            client.save.SetSerializedValue("Thing", NeoValueWritePayload.FromValueReference(id));
            heard.Clear();
            client.save.Get<NeoMemberClassWritable>("Thing").Get<NeoMemberIntWritable>("Count").Set(9);
            CollectionAssert.AreEqual(new[] { 9d }, heard);
            Assert.That(client.SerializeSaveData(), Does.Not.Contain("changeListeners"));
        }

        private static Instruction CountSubscription() => new AddChangeListenerInstruction
        {
            type = InstructionKind.AddChangeListener,
            target = new ChangeListenerTarget
            {
                owner = new VariablePointer { type = PointerKind.Variable, variableId = "__this__" },
                memberId = "thing-count",
                typeInfo = IntTypeInfo(),
                writability = "save",
            },
            listener = new MemberTargetPointer
            {
                type = PointerKind.MemberTarget,
                memberId = "count-handler",
                receiver = new CallReceiver
                {
                    kind = CallReceiverKind.Instance,
                    pointer = new VariablePointer { type = PointerKind.Variable, variableId = "__this__" },
                },
            },
        };

        private static void AddCountListenerHandler(ProjectData data)
        {
            data.classes["thing-class"].schema["Changed"] = "count-handler";
            data.members["count-handler"] = new FunctionMember
            {
                id = "count-handler",
                projectId = "p75-project",
                name = "Changed",
                kind = MemberKind.Function,
                returnTypeInfo = new VoidTypeInfo { type = MemberKind.Void, required = true },
                argumentTypes = new[] { new FunctionArgumentTypeInfo { name = "next", type = MemberKind.Int, required = true } },
            };
        }

        private sealed class ResolvedThing : NeoGeneratedClassValue
        {
            internal ResolvedThing(NeoClient client, NeoMemberClass node, bool readOnly)
                : base(client, node, "thing-class", readOnly, node.ownership) { }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MaterializedReplacementDoesNotReplayOnInputChanges(bool combinedWrite)
        {
            var data = BuildProjectData();
            data.classes["save-root-class"].schema["Input"] = "input-member";
            data.members["input-member"] = new IntMember
            {
                id = "input-member",
                name = "Input",
                kind = MemberKind.Int,
                Storage = NeoMemberStorage.Save,
                defaultValue = new NumberMemberValueBase { value = 1 },
            };
            data.values["input-value"] = new NumberMemberValue { id = "input-value", value = 1 };
            ((ObjectMemberValue)data.values["value-save"]).value!["Input"] = "input-value";
            data.values["stored-count"] = new NumberMemberValue { id = "stored-count", value = 5 };
            ((ObjectMemberValue)data.values["thing-instance"]).value!["Count"] = "stored-count";
            var initializer = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = new[] { ConstructorVariable("__root__", ClassType("__root__")) },
                typeInfo = IntTypeInfo(),
                instructions = new Instruction[] { new ReturnInstruction
                {
                    type = InstructionKind.Return,
                    pointer = PointerKeyOf(PointerKeyOf(RootPointer(), "Save"), "Input"),
                } },
            };
            ((IntMember)data.members["thing-count"]).defaultValue = new NumberMemberValueBase
            {
                init = new InitializerBody { code = "root.Save.Input", compiled = initializer },
            };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            initializer.instructions = new Instruction[]
            {
                new ThrowInstruction { type = InstructionKind.Throw, pointer = StringLiteral("876") },
            };
            var replacement = (ObjectMemberValue)client.CloneRowForWrite(data.values["thing-instance"]);
            replacement.value!["Count"] = "new-count";
            var plan = new NeoWritePlan(client);
            plan.Set(NeoValueOwnership.Save, new NumberMemberValue { id = "new-count", value = 42 });
            plan.Set(NeoValueOwnership.Save, replacement);
            plan.Remove(NeoValueOwnership.Save, "stored-count");
            Assert.DoesNotThrow(() => plan.Commit(), "A complete stored replacement needs no constructor defaults.");
            Assert.That(client.save.Get<NeoMemberClassWritable>("Thing").Get<NeoMemberIntWritable>("Count").value!.value, Is.EqualTo(42));
            var inputChange = new NeoWritePlan(client);
            if (combinedWrite)
            {
                var another = (ObjectMemberValue)client.CloneRowForWrite(replacement);
                another.value!["Count"] = "third-count";
                inputChange.Set(NeoValueOwnership.Save, another);
                inputChange.Set(NeoValueOwnership.Save, new NumberMemberValue { id = "third-count", value = 43 });
                inputChange.Remove(NeoValueOwnership.Save, "new-count");
            }
            inputChange.Set(NeoValueOwnership.Save, new NumberMemberValue { id = "input-value", value = 9 });
            int constructions = client.VirtualConstructionCount;
            Assert.DoesNotThrow(() => inputChange.Commit());
            Assert.That(client.VirtualConstructionCount, Is.EqualTo(constructions));
            Assert.That(client.save.Get<NeoMemberIntWritable>("Input").value!.value, Is.EqualTo(9));
            Assert.That(client.save.Get<NeoMemberClassWritable>("Thing").Get<NeoMemberIntWritable>("Count").value!.value, Is.EqualTo(combinedWrite ? 43 : 42));
        }

        [Test]
        public void CompleteCloneDoesNotReplayConstructorButSparseEditStillDoes()
        {
            ProjectData data = BuildGenericConstructorProjectData();
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var action = data.constructors["thing-ctor"].action!;
            action.instructions = new Instruction[]
            {
                new ThrowInstruction { type = InstructionKind.Throw, pointer = StringLiteral("987") },
            };
            string clone = client.CloneValueReference("thing-instance", NeoValueOwnership.Save);
            Assert.That(client.TryGetValue(NeoValueOwnership.Session, clone, out ObjectMemberValue? root), Is.True);
            Assert.That(root!.value, Contains.Key("Payload"));
            var attached = (ObjectMemberValue)client.CloneRowForWrite(root);
            attached.containerId = "runtime-container";
            var attach = new NeoWritePlan(client);
            attach.Set(NeoValueOwnership.Session, new ArrayMemberValue { id = "runtime-container", value = Array.Empty<string>() });
            attach.Set(NeoValueOwnership.Session, attached);
            Assert.DoesNotThrow(() => attach.Commit(), "Container membership does not change a complete graph's construction recipe.");
            var sparse = (ObjectMemberValue)client.CloneRowForWrite(root);
            sparse.value!.Remove("Payload");
            var plan = new NeoWritePlan(client);
            plan.Set(NeoValueOwnership.Session, sparse);
            Assert.Throws<InvalidOperationException>(() => plan.Commit());
            Assert.That(client.TryGetValue(NeoValueOwnership.Session, clone, out ObjectMemberValue? unchanged), Is.True);
            Assert.That(unchanged!.value, Contains.Key("Payload"), "A failed sparse replay must leave the complete clone unchanged.");
        }

        [Test]
        public void CompleteLocalGraphKeepsAlreadyAbsentLiteralDefaultsWithoutReplay()
        {
            ProjectData data = BuildProjectData();
            data.classes["thing-class"].constructorIds = new[] { "thing-ctor" };
            var action = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = new[]
                {
                    ConstructorVariable("__this__", ClassType("thing-class")),
                    ConstructorVariable("__root__", ClassType("__root__")),
                },
                typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                instructions = Array.Empty<Instruction>(),
            };
            data.constructors["thing-ctor"] = new ConstructorRecord
            {
                id = "thing-ctor",
                classId = "thing-class",
                projectId = "p75-project",
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                action = action,
            };
            ((ObjectMemberValue)data.values["thing-instance"]).instanceConstructorId = "thing-ctor";
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            const string clone = "constructed-session-root";
            var defaulted = ObjectValue(clone, "thing-class");
            defaulted.instanceConstructorId = "thing-ctor";
            defaulted.constructorArgs = new Dictionary<string, JToken?>();
            client.PublishConstructedSessionRows(new List<MemberValue> { defaulted });
            action.instructions = new Instruction[]
            {
                new ThrowInstruction { type = InstructionKind.Throw, pointer = StringLiteral("987") },
            };
            var attached = (ObjectMemberValue)client.CloneRowForWrite(defaulted);
            attached.containerId = "runtime-container";
            var plan = new NeoWritePlan(client);
            plan.Set(NeoValueOwnership.Session, new ArrayMemberValue { id = "runtime-container", value = Array.Empty<string>() });
            plan.Set(NeoValueOwnership.Session, attached);
            Assert.DoesNotThrow(() => plan.Commit(), "An already absent literal field resolves from its declaration.");
            var node = new NeoMemberClassWritable(client, (ClassMember)data.members["thing-member"], clone, NeoValueOwnership.Session);
            Assert.That(node.Get<NeoMemberIntWritable>("Count").value!.value, Is.EqualTo(5));
            var pinned = (ObjectMemberValue)client.CloneRowForWrite(attached);
            pinned.id = "pinned-session-root";
            pinned.value!["Count"] = "pinned-count";
            client.PublishConstructedSessionRows(new List<MemberValue>
            {
                pinned, new NumberMemberValue { id = "pinned-count", value = 17 },
            });
            var cleared = (ObjectMemberValue)client.CloneRowForWrite(pinned);
            cleared.value!.Remove("Count");
            var clear = new NeoWritePlan(client);
            clear.Set(NeoValueOwnership.Session, cleared);
            clear.Remove(NeoValueOwnership.Session, "pinned-count");
            StringAssert.Contains("987", Assert.Throws<InvalidOperationException>(() => clear.Commit())!.Message,
                "Removing a stored pin must replay, even when its declaration has a literal default.");
        }

        [Test]
        public void VirtualDictionaryPathsKeepEscapingAndUtf8Ids()
        {
            var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            string path = (string)typeof(NeoClient).GetMethod("AppendVirtualPath", flags)!.Invoke(null,
                new object[] { "$", "dictionary", "key", "Quote\"/\\\n🌱", false })!;
            Assert.That(path, Is.EqualTo("$/{\"kind\":\"dictionary\",\"key\":\"Quote\\\"/\\\\\\n🌱\"}"));
            Assert.That(NeoClient.VirtualValueId("thing-instance", "path:<inline>:" + path),
                Is.EqualTo("0e79ed19-10e0-540d-8219-7a0732d2128d"));
        }

        [TestCase("Child", "\"Child\"")]
        [TestCase("", "\"\"")]
        [TestCase(" ~<>&'/", "\" ~<>&'/\"")]
        [TestCase("tab\tkey", "\"tab\\tkey\"")]
        [TestCase("bell\u0007", "\"bell\\u0007\"")]
        [TestCase("delete\u007f", "\"delete\u007f\"")]
        [TestCase("café", "\"café\"")]
        [TestCase("line\u2028separator", "\"line\u2028separator\"")]
        [TestCase("paragraph\u2029separator", "\"paragraph\u2029separator\"")]
        public void VirtualPathKeysEncodeAsJsonStrings(string key, string encoded)
        {
            // JSON.stringify's spelling, which escapes no printable character.
            var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            string path = (string)typeof(NeoClient).GetMethod("AppendVirtualPath", flags)!.Invoke(null,
                new object[] { "$", "dictionary", "key", key, false })!;
            Assert.That(path, Is.EqualTo("$/{\"kind\":\"dictionary\",\"key\":" + encoded + "}"));
        }

        [TestCase("unicode:🌱 café 中文", "7ddc982c-bb1a-5add-89f1-94598dbf520d")]
        [TestCase("", "9948e8b3-192c-55d3-9cc7-9c0d4007033d")]
        public void VirtualIdsKeepUtf8AndSystemNamespaceParity(string sourceIdentity, string expected)
        {
            Assert.That(NeoClient.VirtualValueId("thing-instance", sourceIdentity), Is.EqualTo(expected));
            Assert.That(NeoClient.VirtualValueId("system_thing-instance", sourceIdentity), Is.EqualTo("system_" + expected));
        }

        [Test]
        public void LongVirtualIdentityKeepsUtf8BytesAndNamespace()
        {
            string source = new string('é', 400);
            Assert.AreEqual("28011562-42c8-567f-ae42-630d8343f989", NeoClient.VirtualValueId("根", source));
            Assert.AreEqual("system_28011562-42c8-567f-ae42-630d8343f989", NeoClient.VirtualValueId("system_根", source));
        }

        [TestCase(0)]
        [TestCase(2000)]
        public void FailedReplayReclaimsTemporaryRowsAndPreservesExistingSessionState(int unrelatedRows)
        {
            ProjectData data = BuildGenericConstructorProjectData();
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var retained = new List<MemberValue>();
            for (int i = 0; i < unrelatedRows; i++)
                retained.Add(new NumberMemberValue { id = "retained-" + i, value = i });
            client.PublishConstructedSessionRows(retained);
            var before = client.sessionValues.ToDictionary(pair => pair.Key, pair => pair.Value);
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var replay = typeof(NeoClient).GetMethod("ExpandVirtualInstanceRoot", flags)!;
            var action = data.constructors["thing-ctor"].action!;
            Instruction[] original = action.instructions;
            action.instructions = new Instruction[]
            {
                new ThrowInstruction { type = InstructionKind.Throw, pointer = StringLiteral("123") },
            };
            for (int attempt = 0; attempt < 3; attempt++)
            {
                var error = Assert.Throws<System.Reflection.TargetInvocationException>(() =>
                    replay.Invoke(client, new object?[] { data.values["thing-instance"], null }));
                StringAssert.Contains("123", error!.InnerException!.Message);
                CollectionAssert.AreEquivalent(before.Keys, client.sessionValues.Keys);
                foreach (var pair in before)
                    Assert.AreSame(pair.Value, client.sessionValues[pair.Key]);
            }
            action.instructions = original;
            Assert.DoesNotThrow(() => replay.Invoke(client, new object?[] { data.values["thing-instance"], null }));
            CollectionAssert.AreEquivalent(before.Keys, client.sessionValues.Keys);
        }

        [Test]
        public void NestedReplayCleanupPreservesAnExistingSessionClone()
        {
            ProjectData data = BuildNestedProjectData();
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            string retainedId = client.CloneValueReference("thing-instance", NeoValueOwnership.Save);
            var retained = new NeoMemberClassWritable(client, (ClassMember)data.members["thing-member"], retainedId, NeoValueOwnership.Session);
            var retainedCount = retained.Get<NeoMemberClassWritable>("Nested").Get<NeoMemberClassWritable>("Deep").Get<NeoMemberIntWritable>("Count");
            retainedCount.Set(19);
            var before = client.sessionValues.ToDictionary(pair => pair.Key, pair => pair.Value);
            var count = (IntMember)data.members["deep-count"];
            var original = count.defaultValue;
            var replay = typeof(NeoClient).GetMethod("ExpandVirtualInstanceRoot",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            count.defaultValue = new NumberMemberValueBase
            {
                init = new InitializerBody
                {
                    code = "throw nested failure",
                    compiled = new FunctionWithReturnType
                    {
                        compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                        parameters = Array.Empty<Variable>(),
                        typeInfo = IntTypeInfo(),
                        instructions = new Instruction[] { new ThrowInstruction { type = InstructionKind.Throw, pointer = StringLiteral("nested failure") } },
                    },
                },
            };
            for (int attempt = 0; attempt < 3; attempt++)
            {
                var error = Assert.Throws<System.Reflection.TargetInvocationException>(() =>
                    replay.Invoke(client, new object?[] { data.values["thing-instance"], null }));
                Assert.That(error!.InnerException!.Message, Does.Contain("nested failure"));
                CollectionAssert.AreEquivalent(before.Keys, client.sessionValues.Keys);
                foreach (var pair in before)
                    Assert.That(client.sessionValues[pair.Key], Is.SameAs(pair.Value));
                Assert.That(retainedCount.value!.value, Is.EqualTo(19));
            }
            count.defaultValue = original;
            Assert.DoesNotThrow(() => replay.Invoke(client, new object?[] { data.values["thing-instance"], null }));
            CollectionAssert.AreEquivalent(before.Keys, client.sessionValues.Keys);
            Assert.That(retainedCount.value!.value, Is.EqualTo(19));
            // The normal replay caller refreshes wrappers after expanding roots.
            typeof(NeoClient).GetMethod("RefreshAllVirtualWrapperTrees",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(client, null);
            Assert.That(client.save.Get<NeoMemberClassWritable>("Thing").Get<NeoMemberClassWritable>("Nested")
                .Get<NeoMemberClassWritable>("Deep").Get<NeoMemberIntWritable>("Count").value!.value, Is.EqualTo(5));
        }

        [Test]
        public void ReadOnlyComputedClassProjectionRetainsRuntimeOwnership()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildProjectData());
            var thing = client.save.Get<NeoMemberClassWritable>("Thing");
            thing.Get<NeoMemberIntWritable>("Count").Set(73);
            var runtime = NSGetterEvaluator.UnwrapRow(thing.value!,
                new NSGetterEvaluator.Context(client, null, null), NeoValueOwnership.Save);
            using var projected = NeoGeneratedTypesSupport.ReadRequiredNSPropertyClass<NeoMemberClass>(
                client, runtime, false, (_, node) => node, (_, node) => node);
            Assert.That(projected.ownership, Is.EqualTo(NeoValueOwnership.Save));
            Assert.That(projected.Get<NeoMemberInt>("Count").value!.value, Is.EqualTo(73));
        }

        [TestCase(0)]
        [TestCase(2000)]
        public void RepeatedClassResolutionKeepsTheGeneratedViewsRegisteredNode(int unrelatedValues)
        {
            var data = BuildProjectData();
            for (int i = 0; i < unrelatedValues; i++)
                data.values["unrelated-" + i] = ObjectValue("unrelated-" + i, "thing-class");
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var factories = new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
            {
                ["thing-class"] = (c, n) => NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                    c, n, (owner, node) => new ResolvedThing(owner, node, true)),
            };
            var writable = new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>
            {
                ["thing-class"] = (c, n) => NeoGeneratedTypesSupport.GetOrCreateGeneratedClassValue(
                    c, n, (owner, node) => new ResolvedThing(owner, node, false)),
            };
            var first = (ResolvedThing)NeoGeneratedTypesSupport.ResolveClassValue(
                client, "thing-instance", factories, writable)!;
            Assert.That(first.BackingNode.member.id, Is.EqualTo("thing-member"));
            Assert.That(first.BackingNode.Get<NeoMemberInt>("Count").value!.value, Is.EqualTo(5));
            Assert.That(client.InferMemberParents("thing-instance").Select(p => p.Key), Is.EqualTo(new[] { "value-save" }));
            for (int i = 0; i < 3; i++)
            {
                var next = NeoGeneratedTypesSupport.ResolveClassValue(client, "thing-instance", factories, writable);
                Assert.AreSame(first, next);
                Assert.IsTrue(client.TryGetNode(first.BackingNode.member.RuntimeDeclarationIdentity,
                    first.BackingNode.overrideValueId, first.BackingNode.ownership, out var registered));
                Assert.AreSame(first.BackingNode, registered,
                    "Repeated renderer/native resolution must not replace the node that refreshes this cached view.");
            }
        }

        [Test]
        public void LookupFindsCollectionInsideSparseInstance()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildUnorderedListProjectData());
            var items = client.save.Get<NeoMemberClassWritable>("Thing").Get<NeoMemberList>("Items");
            Assert.IsTrue(client.TryResolveLookupCollectionValueId("thing-items", null, out string? target));
            Assert.AreEqual(items.value!.id, target);
            Assert.IsFalse(client.saveValues.ContainsKey(target!));
        }

        [Test]
        public void LookupBindingTracksStoredReplacementAndVirtualRetirement()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildUnorderedListProjectData());
            var thing = client.save.Get<NeoMemberClassWritable>("Thing");
            string original = thing.Get<NeoMemberList>("Items").value!.id;
            Assert.That(client.TryResolveLookupCollectionValueId("thing-items", null, out var target), Is.True);
            Assert.That(target, Is.EqualTo(original));
            var root = (ObjectMemberValue)client.CloneRowForWrite(thing.value!);
            root.value!["Items"] = "replacement-items";
            var replace = new NeoWritePlan(client);
            replace.Set(NeoValueOwnership.Save, new ArrayMemberValue { id = "replacement-items", value = Array.Empty<string>() });
            replace.Set(NeoValueOwnership.Save, root);
            replace.Commit();
            Assert.That(client.TryResolveLookupCollectionValueId("thing-items", null, out target), Is.True);
            Assert.That(target, Is.EqualTo("replacement-items"));
            var cleared = (ObjectMemberValue)client.CloneRowForWrite(root);
            cleared.value!.Remove("Items");
            var clear = new NeoWritePlan(client);
            clear.Set(NeoValueOwnership.Save, cleared);
            clear.Commit();
            Assert.That(client.TryResolveLookupCollectionValueId("thing-items", null, out target), Is.True);
            Assert.That(target, Is.EqualTo(original));
        }

        [Test]
        public void LookupBindingKeepsAmbiguityAcrossConstructorPublicationAndRemoval()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(BuildUnorderedListProjectData());
            Assert.That(client.TryResolveLookupCollectionValueId("thing-items", null, out var original), Is.True);
            client.PublishConstructedSessionRows(new List<MemberValue>
            {
                ObjectValue("other-parent", "thing-class", new Dictionary<string, string> { ["Items"] = "other-items" }),
                new ArrayMemberValue { id = "other-items", value = Array.Empty<string>() },
            });
            Assert.That(client.TryResolveLookupCollectionValueId("thing-items", null, out _), Is.False,
                "Distinct bindings must remain ambiguous rather than selecting the first indexed row.");
            var remove = new NeoWritePlan(client);
            remove.Remove(NeoValueOwnership.Session, "other-parent");
            remove.Remove(NeoValueOwnership.Session, "other-items");
            remove.Commit();
            Assert.That(client.TryResolveLookupCollectionValueId("thing-items", null, out var target), Is.True);
            Assert.That(target, Is.EqualTo(original));
        }

        [Test]
        public void NullSavedOverlayPreservesAuthoredConstructorDefaults()
        {
            var data = BuildProjectData();
            data.classes["thing-class"].allowedStorage = NeoMemberStorage.Inherit;
            var member = (ClassMember)data.members["thing-member"];
            member.Storage = NeoMemberStorage.Inherit;
            member.Requirement = NeoMemberRequirementKind.Optional;
            data.classes["assets-root-class"].schema["Thing"] = member.id;
            ((ObjectMemberValue)data.values["value-assets"]).value!["Thing"] = "thing-instance";
            ((IntMember)data.members["thing-count"]).defaultValue = new NumberMemberValueBase
            {
                init = new InitializerBody
                {
                    code = "5",
                    compiled = new FunctionWithReturnType
                    {
                        compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                        parameters = new[] { ConstructorVariable("__root__", ClassType("__root__")) },
                        typeInfo = IntTypeInfo(),
                        instructions = new Instruction[] { new ReturnInstruction { type = InstructionKind.Return, pointer = IntLiteral(5) } },
                    },
                },
            };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var asset = client.assets.Get<NeoMemberClass>("Thing");
            var saved = client.save.Get<NeoMemberClassWritable>("Thing");
            var original = asset.Get<NeoMemberInt>("Count").value!;
            client.ImportValueReference(NeoValueOwnership.Save, "thing-instance", out _, "thing-instance");
            client.SetSaveValue(new ObjectMemberValue { id = "thing-instance", classId = "thing-class", value = null });
            Assert.IsNull(saved.value!.value);
            Assert.AreEqual(5, asset.Get<NeoMemberInt>("Count").value!.value);
            Assert.AreEqual(original.id, asset.Get<NeoMemberInt>("Count").value!.id);
            var reset = new NeoWritePlan(client);
            reset.Remove(NeoValueOwnership.Save, "thing-instance");
            reset.Commit();
            Assert.AreEqual(5, saved.Get<NeoMemberIntWritable>("Count").value!.value);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AssigningAssetOwnedValueToSaveSlotLeavesSourceIntact(bool virtualSource)
        {
            var data = BuildNestedProjectData();
            foreach (string classId in new[] { "thing-class", "nested-class", "deep-class" })
                data.classes[classId].allowedStorage = NeoMemberStorage.Inherit;
            data.members["source-member"] = new ClassMember
            {
                id = "source-member",
                projectId = "p75-project",
                name = "Source",
                kind = MemberKind.Class,
                DeclaredClassId = "thing-class",
                Requirement = NeoMemberRequirementKind.Required,
                Storage = NeoMemberStorage.Inherit,
            };
            data.members["held-member"] = new ClassMember
            {
                id = "held-member",
                projectId = "p75-project",
                name = "Held",
                kind = MemberKind.Class,
                DeclaredClassId = "nested-class",
                Requirement = NeoMemberRequirementKind.Optional,
                Storage = NeoMemberStorage.Save,
                defaultValue = new ObjectMemberValueBase { value = null },
            };
            data.classes["assets-root-class"].schema["Source"] = "source-member";
            data.classes["save-root-class"].schema["Held"] = "held-member";
            ((ObjectMemberValue)data.values["value-assets"]).value!["Source"] = "source-thing";
            var source = ObjectValue("source-thing", "thing-class");
            if (!virtualSource)
            {
                source.value!["Nested"] = "source-nested";
                data.values["source-nested"] = ObjectValue("source-nested", "nested-class");
            }
            data.values["source-thing"] = source;
            string content;
            string sourceId;
            using (var client = NeoTestSaveStack.ClientFromSchema(data))
            {
                var nested = client.assets.Get<NeoMemberClass>("Source").Get<NeoMemberClass>("Nested");
                sourceId = nested.value!.id;
                client.save.SetSerializedValue("Held", NeoValueWritePayload.FromValueReference(sourceId));
                var held = client.save.Get<NeoMemberClassWritable>("Held");
                Assert.AreNotEqual(sourceId, held.value!.id,
                    "The Save slot owns a copy; the asset parent keeps its own value.");
                Assert.IsFalse(client.saveValues.ContainsKey(sourceId),
                    "A Save row at the source id would shadow it for every Save reader.");
                held.Get<NeoMemberClassWritable>("Deep").Get<NeoMemberIntWritable>("Count").Set(9);
                client.save.SetSerializedValue("Held", null);
                Assert.IsNull(held.value?.value);
                Assert.IsTrue(client.TryGetValue(sourceId, out ObjectMemberValue? seen));
                Assert.IsNotNull(seen!.value, "Clearing the slot must not clear the source for unscoped readers.");
                Assert.AreEqual(5, nested.Get<NeoMemberClass>("Deep").Get<NeoMemberInt>("Count").value!.value);
                content = client.SerializeSaveData();
            }
            using var reloaded = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: content);
            var reloadedNested = reloaded.assets.Get<NeoMemberClass>("Source").Get<NeoMemberClass>("Nested");
            Assert.AreEqual(sourceId, reloadedNested.value!.id);
            Assert.AreEqual(5, reloadedNested.Get<NeoMemberClass>("Deep").Get<NeoMemberInt>("Count").value!.value);
        }

        [TestCase(false, false, false)]
        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        [TestCase(false, false, true)]
        public void NestedLeafDependencyKeepsItsMaterializedGraph(bool parentReadsResult, bool parentWritesResult, bool readOnlyName)
        {
            var data = BuildProjectData();
            data.classes["save-root-class"].schema["Input"] = "input-member";
            data.members["input-member"] = new IntMember
            {
                id = "input-member",
                name = "Input",
                kind = MemberKind.Int,
                Storage = NeoMemberStorage.Save,
                defaultValue = new NumberMemberValueBase { value = 1 },
            };
            data.values["input-value"] = new NumberMemberValue { id = "input-value", value = 1 };
            ((ObjectMemberValue)data.values["value-save"]).value!["Input"] = "input-value";
            data.classes["save-root-class"].schema["Unrelated"] = "unrelated-member";
            data.members["unrelated-member"] = new IntMember
            {
                id = "unrelated-member",
                name = "Unrelated",
                kind = MemberKind.Int,
                Storage = NeoMemberStorage.Save,
                defaultValue = new NumberMemberValueBase { value = 0 },
            };
            data.values["unrelated-value"] = new NumberMemberValue { id = "unrelated-value", value = 0 };
            ((ObjectMemberValue)data.values["value-save"]).value!["Unrelated"] = "unrelated-value";
            data.classes["leaf-class"] = new NeoSchemaClass
            {
                id = "leaf-class",
                name = "Leaf",
                projectId = "p75-project",
                schema = new Dictionary<string, string> { ["Count"] = "leaf-count", ["Name"] = "leaf-name" },
            };
            data.members["leaf-name"] = new StringMember { id = "leaf-name", name = "Name", kind = MemberKind.String, defaultValue = new StringMemberValueBase { value = "default" } };
            // A readonly literal is a constant: only a stage that writes it stores it.
            if (readOnlyName)
                data.members["leaf-name"].Mutability = NeoMemberMutabilityKind.ReadOnly;
            data.members["leaf-count"] = new IntMember
            {
                id = "leaf-count",
                name = "Count",
                kind = MemberKind.Int,
                defaultValue = new NumberMemberValueBase
                {
                    init = Init(IntTypeInfo(),
                    PointerKeyOf(new ReferencePointer { type = PointerKind.Reference, valueId = "value-save" }, "Input"))
                },
            };
            data.classes["thing-class"].schema["Leaf"] = "thing-leaf";
            data.members["thing-leaf"] = new ClassMember
            {
                id = "thing-leaf",
                name = "Leaf",
                kind = MemberKind.Class,
                DeclaredClassId = "leaf-class",
                defaultValue = new ObjectMemberValueBase
                {
                    init = Init(ClassType("leaf-class"), new FunctionPointer
                    {
                        type = PointerKind.Function,
                        function = new DeclaredConstructorFunction
                        {
                            type = FunctionKind.DeclaredConstructor,
                            info = new DeclaredConstructorInfo
                            {
                                schemaClassInfo = ClassType("leaf-class"),
                                args = Array.Empty<DeclaredConstructorArgument>(),
                                fields = new[] { new FunctionClassConstructorField
                            {
                                schemaKey = "Name", memberId = "leaf-name",
                                valuePointer = new ValuePointer { type = PointerKind.Value,
                                    value = new Value { typeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = true }, value = "call-site" } },
                            } },
                            },
                        },
                    })
                },
            };
            if (parentReadsResult || parentWritesResult)
            {
                data.classes["thing-class"].constructorIds = new[] { "thing-ctor" };
                ((ObjectMemberValue)data.values["thing-instance"]).instanceConstructorId = "thing-ctor";
                var receiver = new VariablePointer { type = PointerKind.Variable, variableId = "__this__" };
                data.constructors["thing-ctor"] = new ConstructorRecord
                {
                    id = "thing-ctor",
                    classId = "thing-class",
                    projectId = "p75-project",
                    argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                    action = new FunctionWithReturnType
                    {
                        compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                        parameters = new[] { ConstructorVariable("__this__", ClassType("thing-class")), ConstructorVariable("__root__", ClassType("__root__")) },
                        typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                        instructions = new Instruction[]
                        {
                            new AssignInstruction
                            {
                                type = InstructionKind.Assign, operatorValue = "=",
                                target = new WriteTarget { pointer = parentWritesResult ? PointerKeyOf(PointerKeyOf(receiver, "Leaf"), "Count") : PointerKeyOf(receiver, "Count"), typeInfo = IntTypeInfo(), writability = WritabilityKind.Session },
                                pointer = parentWritesResult ? new ValuePointer { type = PointerKind.Value, value = new Value { typeInfo = IntTypeInfo(), value = 99 } } : PointerKeyOf(PointerKeyOf(receiver, "Leaf"), "Count"),
                            },
                        },
                    },
                };
            }
            data.classes["leaf-class"].constructorIds = new[] { "replacement-leaf-ctor" };
            data.constructors["replacement-leaf-ctor"] = new ConstructorRecord
            {
                id = "replacement-leaf-ctor",
                classId = "leaf-class",
                projectId = "p75-project",
                argumentTypes = new[] { new FunctionArgumentTypeInfo { name = "config", type = MemberKind.Class, classId = "save-root-class", required = true } },
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[] { ConstructorVariable("__this__", ClassType("leaf-class")), ConstructorVariable("__root__", ClassType("__root__")), ConstructorVariable("__arg_0__", ClassType("save-root-class")) },
                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                    instructions = new Instruction[] { new AssignInstruction
                    {
                        type = InstructionKind.Assign, operatorValue = "=",
                        target = new WriteTarget
                        {
                            pointer = PointerKeyOf(new VariablePointer { type = PointerKind.Variable, variableId = "__this__" }, "Name"),
                            typeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = true }, writability = WritabilityKind.Session,
                        },
                        pointer = new ValuePointer { type = PointerKind.Value, value = new Value
                            { typeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = true }, value = "replacement" } },
                    } },
                },
            };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var thing = client.save.Get<NeoMemberClassWritable>("Thing");
            var sibling = thing.Get<NeoMemberIntWritable>("Count");
            var leaf = thing.Get<NeoMemberClassWritable>("Leaf");
            string leafId = leaf.value!.id;
            string valueId = leaf.Get<NeoMemberIntWritable>("Count").value!.id;
            client.TryGetValue(sibling.value!.id, out MemberValue? originalSibling);
            Assert.AreEqual(parentWritesResult ? 99 : 1, leaf.Get<NeoMemberIntWritable>("Count").value!.value);
            int constructions = client.VirtualConstructionCount;
            client.save.Get<NeoMemberIntWritable>("Input").Set(7);
            Assert.AreEqual(parentWritesResult ? 99 : 1, leaf.Get<NeoMemberIntWritable>("Count").value!.value);
            Assert.AreEqual(constructions, client.VirtualConstructionCount);
            Assert.AreEqual("call-site", leaf.Get<NeoMemberStringWritable>("Name").value!.value);
            Assert.AreEqual(leafId, leaf.value!.id);
            Assert.AreEqual(valueId, leaf.Get<NeoMemberIntWritable>("Count").value!.id);
            client.TryGetValue(sibling.value!.id, out MemberValue? nextSibling);
            if (parentReadsResult)
                Assert.AreEqual(1, thing.Get<NeoMemberIntWritable>("Count").value!.value);
            else if (!parentWritesResult)
                Assert.AreSame(originalSibling, nextSibling, "Changing a leaf input must not reconstruct its enclosing graph.");
            client.TryGetValue(valueId, out MemberValue? beforeUnrelatedWrite);
            client.save.Get<NeoMemberIntWritable>("Unrelated").Set(99);
            client.TryGetValue(valueId, out MemberValue? afterUnrelatedWrite);
            Assert.AreSame(beforeUnrelatedWrite, afterUnrelatedWrite,
                "A class reference must depend on the fields read, not every write to its row.");
            var replacement = new NeoWritePlan(client);
            var saveRoot = (ObjectMemberValue)client.CloneRowForWrite(client.save.value!);
            saveRoot.value!["Input"] = "replacement-input";
            replacement.Set(NeoValueOwnership.Save, new NumberMemberValue { id = "replacement-input", value = 11 });
            replacement.Set(NeoValueOwnership.Save, saveRoot);
            replacement.Commit();
            Assert.AreEqual(parentWritesResult ? 99 : 1, leaf.Get<NeoMemberIntWritable>("Count").value!.value);
            if (parentReadsResult)
                Assert.AreEqual(1, thing.Get<NeoMemberIntWritable>("Count").value!.value);
            leaf.Get<NeoMemberIntWritable>("Count").Set(42);
            if (parentReadsResult)
                Assert.AreEqual(1, thing.Get<NeoMemberIntWritable>("Count").value!.value);
            client.save.Get<NeoMemberIntWritable>("Input").Set(9);
            Assert.AreEqual(42, leaf.Get<NeoMemberIntWritable>("Count").value!.value, "Stored field overrides must survive independent replay.");

            if (!parentReadsResult && !parentWritesResult)
            {
                var replaced = (ObjectMemberValue)client.CloneRowForWrite(leaf.value!);
                replaced.instanceConstructorId = "replacement-leaf-ctor";
                replaced.constructorArgs = new()
                {
                    ["__arg_0__"] = new JValue("value-save")
                };
                replaced.value = new();
                var replacePlan = new NeoWritePlan(client);
                replacePlan.Remove(NeoValueOwnership.Save, valueId);
                replacePlan.Set(NeoValueOwnership.Save, replaced);
                replacePlan.Commit();
                var currentLeaf = thing.Get<NeoMemberClassWritable>("Leaf");
                Assert.AreEqual("replacement", currentLeaf.Get<NeoMemberStringWritable>("Name").value!.value,
                    "Replacing a nested constructor must not restore the old call-site initializer.");
                client.save.Get<NeoMemberIntWritable>("Input").Set(12);
                Assert.AreEqual("replacement", currentLeaf.Get<NeoMemberStringWritable>("Name").value!.value);
                Assert.AreEqual(9, currentLeaf.Get<NeoMemberIntWritable>("Count").value!.value);
                string currentCountId = currentLeaf.Get<NeoMemberIntWritable>("Count").value!.id;
                client.TryGetValue(currentCountId, out MemberValue? beforeMetadataOnlyChange);
                var unrelatedPlan = new NeoWritePlan(client);
                var unrelatedRoot = (ObjectMemberValue)client.CloneRowForWrite(client.save.value!);
                unrelatedRoot.value!["Unrelated"] = "other-unrelated-value";
                unrelatedPlan.Set(NeoValueOwnership.Save, new NumberMemberValue { id = "other-unrelated-value", value = 100 });
                unrelatedPlan.Set(NeoValueOwnership.Save, unrelatedRoot);
                unrelatedPlan.Commit();
                client.TryGetValue(currentCountId, out MemberValue? afterMetadataOnlyChange);
                Assert.AreSame(beforeMetadataOnlyChange, afterMetadataOnlyChange,
                    "Stored constructor argument metadata must not read an entire class payload.");
            }

            static InitializerBody Init(TypeInfo type, Pointer pointer) => new()
            {
                code = "fixture",
                compiled = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[] { ConstructorVariable("__root__", ClassType("__root__")) },
                    typeInfo = type,
                    instructions = new Instruction[] { new ReturnInstruction { type = InstructionKind.Return, pointer = pointer } },
                },
            };
        }

        [Test]
        public void NestedLeafWithUnstoredArgumentKeepsCapturedValue()
        {
            // `Leaf = new Leaf(new Config())`: the leaf reads a runtime input but
            // keeps no field for its argument, so its recipe names a row only
            // the owner's replay creates.
            var data = BuildProjectData();
            data.classes["save-root-class"].schema["Input"] = "input-member";
            data.members["input-member"] = new IntMember
            {
                id = "input-member",
                name = "Input",
                kind = MemberKind.Int,
                Storage = NeoMemberStorage.Save,
                defaultValue = new NumberMemberValueBase { value = 1 },
            };
            data.values["input-value"] = new NumberMemberValue { id = "input-value", value = 1 };
            ((ObjectMemberValue)data.values["value-save"]).value!["Input"] = "input-value";
            data.classes["config-class"] = new NeoSchemaClass
            {
                id = "config-class",
                name = "Config",
                projectId = "p75-project",
                schema = new Dictionary<string, string> { ["Size"] = "config-size" },
            };
            data.members["config-size"] = new IntMember
            {
                id = "config-size",
                name = "Size",
                kind = MemberKind.Int,
                defaultValue = new NumberMemberValueBase { value = 3 },
            };
            data.classes["leaf-class"] = new NeoSchemaClass
            {
                id = "leaf-class",
                name = "Leaf",
                projectId = "p75-project",
                schema = new Dictionary<string, string> { ["Count"] = "leaf-count" },
                constructorIds = new[] { "leaf-ctor" },
            };
            data.members["leaf-count"] = new IntMember
            {
                id = "leaf-count",
                name = "Count",
                kind = MemberKind.Int,
                defaultValue = new NumberMemberValueBase
                {
                    init = new InitializerBody
                    {
                        code = "fixture",
                        compiled = new FunctionWithReturnType
                        {
                            compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                            parameters = new[] { ConstructorVariable("__root__", ClassType("__root__")) },
                            typeInfo = IntTypeInfo(),
                            instructions = new Instruction[]
                            {
                                new ReturnInstruction
                                {
                                    type = InstructionKind.Return,
                                    pointer = PointerKeyOf(new ReferencePointer { type = PointerKind.Reference, valueId = "value-save" }, "Input"),
                                },
                            },
                        },
                    },
                },
            };
            data.constructors["leaf-ctor"] = new ConstructorRecord
            {
                id = "leaf-ctor",
                classId = "leaf-class",
                projectId = "p75-project",
                argumentTypes = new[] { new FunctionArgumentTypeInfo { name = "config", type = MemberKind.Class, classId = "config-class", required = true } },
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[] { ConstructorVariable("__this__", ClassType("leaf-class")), ConstructorVariable("__root__", ClassType("__root__")), ConstructorVariable("__arg_0__", ClassType("config-class")) },
                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                    instructions = Array.Empty<Instruction>(),
                },
            };
            data.classes["thing-class"].schema["Leaf"] = "thing-leaf";
            data.members["thing-leaf"] = new ClassMember
            {
                id = "thing-leaf",
                name = "Leaf",
                kind = MemberKind.Class,
                DeclaredClassId = "leaf-class",
                defaultValue = new ObjectMemberValueBase
                {
                    init = new InitializerBody
                    {
                        code = "fixture",
                        compiled = new FunctionWithReturnType
                        {
                            compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                            parameters = new[] { ConstructorVariable("__root__", ClassType("__root__")) },
                            typeInfo = ClassType("leaf-class"),
                            instructions = new Instruction[]
                            {
                                new ReturnInstruction
                                {
                                    type = InstructionKind.Return,
                                    pointer = new FunctionPointer
                                    {
                                        type = PointerKind.Function,
                                        function = new DeclaredConstructorFunction
                                        {
                                            type = FunctionKind.DeclaredConstructor,
                                            info = new DeclaredConstructorInfo
                                            {
                                                schemaClassInfo = ClassType("leaf-class"),
                                                constructorId = "leaf-ctor",
                                                args = new[]
                                                {
                                                    new DeclaredConstructorArgument
                                                    {
                                                        name = "config",
                                                        valuePointer = new FunctionPointer
                                                        {
                                                            type = PointerKind.Function,
                                                            function = new ClassConstructorFunction
                                                            {
                                                                type = FunctionKind.ClassConstructor,
                                                                info = new FunctionClassConstructorInfo
                                                                {
                                                                    schemaClassInfo = ClassType("config-class"),
                                                                    fields = Array.Empty<FunctionClassConstructorField>(),
                                                                },
                                                            },
                                                        },
                                                    },
                                                },
                                                fields = Array.Empty<FunctionClassConstructorField>(),
                                            },
                                        },
                                    },
                                },
                            },
                        },
                    },
                },
            };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var leaf = client.save.Get<NeoMemberClassWritable>("Thing").Get<NeoMemberClassWritable>("Leaf");
            Assert.AreEqual(1, leaf.Get<NeoMemberIntWritable>("Count").value!.value);
            int constructions = client.VirtualConstructionCount;
            client.save.Get<NeoMemberIntWritable>("Input").Set(7);
            Assert.AreEqual(1, leaf.Get<NeoMemberIntWritable>("Count").value!.value);
            client.save.Get<NeoMemberIntWritable>("Input").Set(9);
            Assert.AreEqual(1, leaf.Get<NeoMemberIntWritable>("Count").value!.value);
            Assert.AreEqual(constructions, client.VirtualConstructionCount);
            using var reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: client.SerializeSaveData());
            Assert.AreEqual(1, reopened.save.Get<NeoMemberClassWritable>("Thing").Get<NeoMemberClassWritable>("Leaf").Get<NeoMemberIntWritable>("Count").value!.value);
        }

        [Test]
        public void RemovingAListEntryRetainsUnchangedSiblingConstruction()
        {
            var data = BuildNestedProjectData();
            var nested = ObjectValue("nested-instance", "nested-class");
            nested.instanceConstructorId = null;
            nested.constructorArgs = new();
            data.values[nested.id] = nested;
            ((ObjectMemberValue)data.values["thing-instance"]).value!["Nested"] = nested.id;
            data.classes["thing-class"].schema["Items"] = "items";
            data.members["items"] = new ListMember
            {
                id = "items",
                name = "Items",
                kind = MemberKind.List,
                entryMemberId = "entry",
                defaultValue = new ArrayMemberValueBase { value = new[] { "first", "second" } },
            };
            data.members["entry"] = new StringMember { id = "entry", name = "Entry", kind = MemberKind.String };
            data.values["first"] = new StringMemberValue { id = "first", value = "one" };
            data.values["second"] = new StringMemberValue { id = "second", value = "two" };
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var thing = client.save.Get<NeoMemberClassWritable>("Thing");
            var count = thing.Get<NeoMemberClassWritable>("Nested")
                .Get<NeoMemberClassWritable>("Deep").Get<NeoMemberIntWritable>("Count");
            var before = count.value;
            thing.Get<NeoMemberListWritable>("Items").RemoveAt(0);
            Assert.AreSame(before, count.value, "An unchanged sibling must retain its constructed rows.");
            Assert.AreEqual(1, thing.Get<NeoMemberListWritable>("Items").value!.value!.Length);
            Assert.AreEqual(5, count.value!.value);
        }

        [Test]
        public void BindingScriptRootOnlyCapturesTheRootActuallyRead()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(BuildProjectData());
            var reads = new HashSet<string>();
            using (client.CaptureValueReads(reads))
            {
                var ctx = new NSGetterEvaluator.Context(client, null, null);
                var root = NeoScriptValueMarshaller.ResolveRoot(client, ctx);
                Assert.IsEmpty(reads, "Binding names must not subscribe constructors to unused roots.");
                ctx = ctx.WithRoot(root);
                var getter = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = Array.Empty<Variable>(),
                    typeInfo = IntTypeInfo(),
                    instructions = new Instruction[]
                    {
                        new ReturnInstruction
                        {
                            type = InstructionKind.Return,
                            pointer = PointerKeyOf(PointerKeyOf(PointerKeyOf(RootPointer(), "Save"), "Thing"), "Count"),
                        },
                    },
                };
                Assert.AreEqual(5d, NSGetterEvaluator.Evaluate(getter, ctx));
                Assert.Contains("value-save", reads.ToArray());
                Assert.IsFalse(reads.Contains("value-assets"));
                Assert.IsFalse(reads.Contains("value-session"));
                Assert.Contains(client.save.Get<NeoMemberClassWritable>("Thing")
                    .Get<NeoMemberIntWritable>("Count").value!.id, reads.ToArray());
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void UnstampedStoredClassReadsItsDeclarationDefault(bool overridden)
        {
            ProjectData data = BuildProjectData(defaultCount: 1);
            var thing = ObjectValue("thing-instance", "thing-class");
            if (overridden)
            {
                data.values["stored-count"] = new NumberMemberValue { id = "stored-count", value = 3 };
                thing.value!["Count"] = "stored-count";
            }
            data.values[thing.id] = thing;
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            Assert.AreEqual(overridden ? 3d : 1d, client.save.Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberIntWritable>("Count").value!.value, "C# wrapper");
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            ctx = ctx.WithRoot(NeoScriptRuntimeRoot(client, ctx));
            var getter = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = IntTypeInfo(),
                instructions = new Instruction[]
                {
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = PointerKeyOf(PointerKeyOf(PointerKeyOf(RootPointer(), "Save"), "Thing"), "Count"),
                    },
                },
            };
            Assert.AreEqual(overridden ? 3d : 1d,
                NSGetterEvaluator.Evaluate(getter, ctx), "NeoScript read");
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void NeoScriptReadsOmittedNullableClassDefaults(bool storedOverride, bool partial)
        {
            ProjectData data = BuildProjectData();
            if (partial)
                ((ClassMember)data.members["thing-member"]).Payload = NeoMemberPayloadKind.Partial;
            data.classes["thing-class"].schema["Optional"] = "optional-class";
            data.members["optional-class"] = new ClassMember
            {
                id = "optional-class",
                name = "Optional",
                kind = MemberKind.Class,
                DeclaredClassId = "thing-class",
                Requirement = NeoMemberRequirementKind.Optional,
                defaultValue = new ObjectMemberValueBase { value = null },
            };
            if (storedOverride)
            {
                data.values["optional-value"] = ObjectValue("optional-value", "thing-class");
                ((ObjectMemberValue)data.values["thing-instance"]).value!["Optional"] = "optional-value";
            }
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            ctx = ctx.WithRoot(NeoScriptRuntimeRoot(client, ctx));
            var type = ClassType("thing-class");
            type.required = false;
            var getter = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = type,
                instructions = new Instruction[] { new ReturnInstruction
                {
                    type = InstructionKind.Return,
                    pointer = PointerKeyOf(PointerKeyOf(PointerKeyOf(RootPointer(), "Save"), "Thing"), "Optional"),
                } },
            };
            // Partial objects preserve absent keys rather than inheriting defaults.
            if (partial && !storedOverride)
            {
                Assert.Catch<NSGetterRuntimeError>(() => NSGetterEvaluator.Evaluate(getter, ctx));
                return;
            }
            // Read through NeoScript before constructing a C# child wrapper.
            object? value = NSGetterEvaluator.Evaluate(getter, ctx);
            if (storedOverride)
                Assert.IsNotNull(value);
            else
                Assert.IsNull(value);
        }

        // this.History = new History(); then this.History.Bump(); where Thing
        // is a sparse Asset record and History is a Save-allowed nullable
        // Class member whose default is null.
        [TestCase(false)]
        [TestCase(true)]
        public void ScriptAssignsClassIntoNullSaveSlotOfSparseAssetRecord(bool listEntry)
        {
            ProjectData data = BuildAssetSaveSlotProjectData(listEntry);
            Pointer history = PointerKeyOf(AssetThingPointer(listEntry), "History");
            string saved;
            using (NeoClient client = NeoTestSaveStack.ClientFromSchema(data))
            {
                Assert.IsNull(AssetHistoryCount(client, listEntry), "The slot starts null.");
                Assert.IsNull(EvaluateAssetThingMember(client, listEntry, "History"), "NeoScript reads the indexed null slot.");
                Assert.IsNull(EvaluateAssetThingMember(client, listEntry, "Locked"), "NeoScript reads an inheriting slot's null default.");

                ExecuteSaveInstruction(client, AssignClass(history, NewHistory(), "history-class", WritabilityKind.Save));

                Assert.AreEqual(1, AssetHistoryCount(client, listEntry), "The write lands in the Save overlay.");
                Assert.AreEqual(1d, EvaluateHistoryCount(client, listEntry));

                ExecuteSaveInstruction(client, CallBump(history));

                Assert.AreEqual(2, AssetHistoryCount(client, listEntry), "A method on the new value writes through it.");
                Assert.AreEqual(2d, EvaluateHistoryCount(client, listEntry));
                Assert.IsFalse(client.HasWritableValue(NeoValueOwnership.Save, "thing-instance"), "The Asset record is never cloned into Save.");
                CollectionAssert.IsEmpty(client.FindUnlinkedSaveValueIds());
                saved = client.SerializeSaveData();
            }
            using NeoClient reloaded = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            Assert.AreEqual(2, AssetHistoryCount(reloaded, listEntry), "The Save value survives a reload.");
            Assert.AreEqual(2d, EvaluateHistoryCount(reloaded, listEntry));
        }

        // this.Level = 4; then this.History = new History(); where both are
        // Save-allowed members of the sparse Asset record. The second write
        // re-expands the record, which materializes the first at its id.
        [Test]
        public void SaveWritesUnderSparseAssetRecordStayLinkedOnceMaterialized()
        {
            ProjectData data = BuildAssetSaveSlotProjectData(listEntry: false);
            Pointer level = PointerKeyOf(AssetThingPointer(listEntry: false), "Level");
            string saved;
            using (NeoClient client = NeoTestSaveStack.ClientFromSchema(data))
            {
                ExecuteSaveInstruction(client, new AssignInstruction
                {
                    type = InstructionKind.Assign,
                    operatorValue = "=",
                    target = new WriteTarget { pointer = level, typeInfo = IntTypeInfo(), writability = WritabilityKind.Save },
                    pointer = IntLiteral(4),
                });
                ExecuteSaveInstruction(client, AssignClass(
                    PointerKeyOf(AssetThingPointer(listEntry: false), "History"), NewHistory(), "history-class", WritabilityKind.Save));

                CollectionAssert.IsEmpty(client.FindUnlinkedSaveValueIds(), "Materialized Save slots of an Asset record are storage roots.");
                saved = client.SerializeSaveData();
            }
            using NeoClient reloaded = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            Assert.AreEqual(0, reloaded.RunGarbageCollector(), "The collector keeps the reloaded Save writes.");
            Assert.AreEqual(4, Convert.ToInt32(reloaded.assets.Get<NeoMemberClass>("Thing").Get<NeoMemberInt>("Level").value!.value));
            Assert.AreEqual(1, AssetHistoryCount(reloaded, listEntry: false));
        }

        [Test]
        public void GeneratedSetterAssignsClassIntoNullSaveSlotOfSparseAssetRecord()
        {
            ProjectData data = BuildAssetSaveSlotProjectData(listEntry: false);
            string saved;
            using (NeoClient client = NeoTestSaveStack.ClientFromSchema(data))
            {
                NeoMemberClassWritable thing = NeoGeneratedTypesSupport.AsWritable(client.assets.Get<NeoMemberClass>("Thing"));

                thing.SetSerializedValue("History", MakeHistory(client));

                Assert.AreEqual(1, AssetHistoryCount(client, listEntry: false));
                Assert.AreEqual(1d, EvaluateHistoryCount(client, listEntry: false));
                thing.Get<NeoMemberClassWritable>("History").Get<NeoMemberIntWritable>("Count").Set(3);
                Assert.AreEqual(3, AssetHistoryCount(client, listEntry: false));
                Assert.IsFalse(client.HasWritableValue(NeoValueOwnership.Save, "thing-instance"));
                CollectionAssert.IsEmpty(client.FindUnlinkedSaveValueIds());
                saved = client.SerializeSaveData();
            }
            using NeoClient reloaded = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            Assert.AreEqual(3, AssetHistoryCount(reloaded, listEntry: false));
        }

        // A nullable Class member that is not Save-allowed stays immutable on
        // the Asset record, from NeoScript and from the generated setter.
        [Test]
        public void NullClassSlotOfSparseAssetRecordWithoutSaveStorageRejectsWrites()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(BuildAssetSaveSlotProjectData(listEntry: false));
            Pointer locked = PointerKeyOf(AssetThingPointer(listEntry: false), "Locked");
            NeoMemberClassWritable thing = NeoGeneratedTypesSupport.AsWritable(client.assets.Get<NeoMemberClass>("Thing"));
            Assert.IsNotNull(thing.ChildValueId("History"), "A Save-allowed null slot has the id its overlay row lands under.");
            Assert.IsNull(thing.ChildValueId("Locked"), "An inheriting null slot shares its parent's store and needs no id.");
            Assert.IsNull(EvaluateAssetThingMember(client, listEntry: false, "Locked"));

            var error = Assert.Catch<NSGetterRuntimeError>(() =>
                ExecuteSaveInstruction(client, AssignClass(locked, NewHistory(), "history-class", WritabilityKind.Save)));
            StringAssert.Contains("'Locked' is not Save-owned", error!.Message);

            Assert.Throws<InvalidOperationException>(() => thing.SetSerializedValue("Locked", MakeHistory(client)));
            Assert.IsNull(thing.Get<NeoMemberClassWritable>("Locked").value?.value);
            Assert.IsNull(EvaluateAssetThingMember(client, listEntry: false, "Locked"));
            CollectionAssert.IsEmpty(client.FindUnlinkedSaveValueIds());
        }

        /// <summary>
        /// <see cref="BuildProjectData"/> with Thing moved onto the Asset
        /// root (or into an Asset list) and given two nullable Class members
        /// whose default is null: a Save-allowed <c>History</c> and an
        /// inherit-storage <c>Locked</c>, plus a Save-allowed <c>Level</c>
        /// int. Thing stays a sparse construction, so none of them has a
        /// stored row.
        /// </summary>
        private static ProjectData BuildAssetSaveSlotProjectData(bool listEntry)
        {
            ProjectData data = BuildProjectData();
            data.classes["save-root-class"].schema.Remove("Thing");
            ((ObjectMemberValue)data.values["value-save"]).value!.Remove("Thing");
            data.classes["thing-class"].allowedStorage = NeoMemberStorage.Inherit;
            var thing = (ClassMember)data.members["thing-member"];
            thing.Storage = NeoMemberStorage.Inherit;
            var assets = (ObjectMemberValue)data.values["value-assets"];
            if (listEntry)
            {
                data.classes["assets-root-class"].schema["Things"] = "assets-things";
                data.members["assets-things"] = new ListMember
                {
                    id = "assets-things",
                    projectId = "p75-project",
                    name = "Things",
                    kind = MemberKind.List,
                    entryMemberId = thing.id,
                    Requirement = NeoMemberRequirementKind.Required,
                };
                assets.value!["Things"] = "assets-things-list";
                data.values["assets-things-list"] = new ArrayMemberValue { id = "assets-things-list", value = new[] { "thing-instance" } };
            }
            else
            {
                data.classes["assets-root-class"].schema["Thing"] = thing.id;
                assets.value!["Thing"] = "thing-instance";
            }
            data.classes["thing-class"].schema["Level"] = "thing-level";
            data.members["thing-level"] = new IntMember
            {
                id = "thing-level",
                projectId = "p75-project",
                name = "Level",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
                Storage = NeoMemberStorage.Save,
                defaultValue = new NumberMemberValueBase { value = 0 },
            };
            data.classes["thing-class"].schema["History"] = "thing-history";
            data.classes["thing-class"].schema["Locked"] = "thing-locked";
            foreach ((string id, string name, NeoMemberStorage storage) in new[]
            {
                ("thing-history", "History", NeoMemberStorage.Save),
                ("thing-locked", "Locked", NeoMemberStorage.Inherit),
            })
            {
                data.members[id] = new ClassMember
                {
                    id = id,
                    projectId = "p75-project",
                    name = name,
                    kind = MemberKind.Class,
                    DeclaredClassId = "history-class",
                    Requirement = NeoMemberRequirementKind.Optional,
                    Storage = storage,
                    defaultValue = new ObjectMemberValueBase { value = null },
                };
            }
            var history = SchemaClass("history-class", "History", NeoMemberStorage.Inherit);
            history.schema["Count"] = "history-count";
            history.schema["Bump"] = "history-bump";
            data.classes[history.id] = history;
            data.members["history-count"] = new IntMember
            {
                id = "history-count",
                projectId = "p75-project",
                name = "Count",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new NumberMemberValueBase { value = 1 },
            };
            // void Bump() { this.Count = 2; }
            NSFunctionMember bump = VoidNSFunction("p75-project", "history-bump", "Bump");
            bump.action!.parameters[0].typeInfo = ClassType("history-class");
            bump.action.instructions = new Instruction[]
            {
                new AssignInstruction
                {
                    type = InstructionKind.Assign,
                    operatorValue = "=",
                    target = new WriteTarget
                    {
                        pointer = PointerKeyOf(new VariablePointer { type = PointerKind.Variable, variableId = "__this__" }, "Count"),
                        typeInfo = IntTypeInfo(),
                        writability = WritabilityKind.Save,
                    },
                    pointer = IntLiteral(2),
                },
            };
            data.members[bump.id] = bump;
            return data;
        }

        private static Pointer AssetThingPointer(bool listEntry)
        {
            Pointer assets = PointerKeyOf(RootPointer(), "Assets");
            if (!listEntry)
                return PointerKeyOf(assets, "Thing");
            return new KeyOfPointer
            {
                type = PointerKind.KeyOf,
                keyOf = new KeyOf { pointer = PointerKeyOf(assets, "Things"), key = IntLiteral(0) },
            };
        }

        private static FunctionPointer NewHistory() => new()
        {
            type = PointerKind.Function,
            function = new ClassConstructorFunction
            {
                type = FunctionKind.ClassConstructor,
                info = new FunctionClassConstructorInfo
                {
                    schemaClassInfo = ClassType("history-class"),
                    fields = Array.Empty<FunctionClassConstructorField>(),
                },
            },
        };

        private static FunctionCallInstruction CallBump(Pointer history) => new()
        {
            type = InstructionKind.FunctionCall,
            call = new CallFunctionPointer
            {
                type = PointerKind.CallFunction,
                memberId = "history-bump",
                receiver = CallReceiver.Instance(history),
                args = Array.Empty<Pointer>(),
                callSiteId = "history-bump-call",
            },
        };

        /// <summary>A Session <c>new History()</c>, as generated C# hands it to a setter.</summary>
        private static NeoValueWritePayload MakeHistory(NeoClient client)
        {
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            NeoScriptExecutionResult result = NeoScriptExecutor.Execute(client, new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = ClassType("history-class"),
                instructions = new Instruction[] { new ReturnInstruction { type = InstructionKind.Return, pointer = NewHistory() } },
            }, new Dictionary<string, object?>(), ctx);
            if (result.IsFailed)
                throw result.Failure!;
            return NeoValueWritePayload.FromValueReference(NeoGeneratedTypesSupport.ValueId(result.ReturnValue)!);
        }

        /// <summary>The generated <c>History</c> getter's read, then its <c>Count</c>.</summary>
        private static int? AssetHistoryCount(NeoClient client, bool listEntry)
        {
            NeoMemberClass thing = listEntry
                ? (NeoMemberClass)client.assets.Get<NeoMemberList>("Things")[0]
                : client.assets.Get<NeoMemberClass>("Thing");
            var history = NeoGeneratedTypesSupport.AsWritable(thing).Get<NeoMemberClassWritable>("History");
            return history.value?.value is null
                ? null
                : Convert.ToInt32(history.Get<NeoMemberInt>("Count").value!.value);
        }

        private static object? EvaluateAssetThingMember(NeoClient client, bool listEntry, string key)
        {
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            ctx = ctx.WithRoot(NeoScriptRuntimeRoot(client, ctx));
            var type = ClassType("history-class");
            type.required = false;
            return NSGetterEvaluator.Evaluate(new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = type,
                instructions = new Instruction[] { new ReturnInstruction
                {
                    type = InstructionKind.Return,
                    pointer = PointerKeyOf(AssetThingPointer(listEntry), key),
                } },
            }, ctx);
        }

        private static object? EvaluateHistoryCount(NeoClient client, bool listEntry)
        {
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            ctx = ctx.WithRoot(NeoScriptRuntimeRoot(client, ctx));
            return NSGetterEvaluator.Evaluate(new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = IntTypeInfo(),
                instructions = new Instruction[] { new ReturnInstruction
                {
                    type = InstructionKind.Return,
                    pointer = PointerKeyOf(PointerKeyOf(AssetThingPointer(listEntry), "History"), "Count"),
                } },
            }, ctx);
        }

        [Test]
        public void UnstampedDefaultsKeepWritesIsolatedAndSurviveSaveReload()
        {
            ProjectData data = BuildProjectData(1);
            UnstampThing(data);
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            var thing = client.save.Get<NeoMemberClassWritable>("Thing");
            NeoMemberIntWritable count = thing.Get<NeoMemberIntWritable>("Count");
            string id = count.value!.id;
            Assert.AreEqual(id, thing.ChildValueId("Count"), "an omitted member resolves at its virtual id");
            count.Set(9);
            Assert.AreEqual(9, count.value!.value);
            Assert.AreEqual(1, ((IntMember)data.members["thing-count"]).defaultValue!.value);
            CollectionAssert.IsEmpty(client.FindUnlinkedSaveValueIds());
            string saved = client.SerializeSaveData();
            client.ApplyExternalSaveContent(saved);
            count = client.save.Get<NeoMemberClassWritable>("Thing").Get<NeoMemberIntWritable>("Count");
            Assert.AreEqual(id, count.value!.id);
            Assert.AreEqual(9, count.value.value);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void UnstampedEnumDefaultUsesSharedDeclaration(bool overridden)
        {
            ProjectData data = BuildProjectData();
            var thing = UnstampThing(data);
            data.classes["thing-class"].schema["Quality"] = "quality";
            data.enums["quality-level"] = new NeoCompose.Runtime.Json.Enum
            {
                id = "quality-level",
                name = "QualityLevel",
                projectId = "p75-project",
                options = new Dictionary<string, EnumOption>
                {
                    ["one-star"] = new EnumOption { text = "OneStar" },
                    ["three-star"] = new EnumOption { text = "ThreeStar" },
                },
            };
            data.members["quality"] = new EnumMember
            {
                id = "quality",
                name = "Quality",
                projectId = "p75-project",
                kind = MemberKind.Enum,
                enumId = "quality-level",
                defaultValue = new ArrayMemberValueBase { value = new[] { "one-star" } },
            };
            if (overridden)
            {
                thing.value!["Quality"] = "quality-override";
                data.values["quality-override"] = new ArrayMemberValue { id = "quality-override", value = new[] { "three-star" } };
            }
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            ctx = ctx.WithRoot(NeoScriptRuntimeRoot(client, ctx));
            var getter = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = new EnumTypeInfo { type = MemberKind.Enum, enumId = "quality-level", required = true },
                instructions = new Instruction[] { new ReturnInstruction
                {
                    type = InstructionKind.Return,
                    pointer = PointerKeyOf(PointerKeyOf(PointerKeyOf(RootPointer(), "Save"), "Thing"), "Quality"),
                } },
            };
            CollectionAssert.AreEqual(new[] { overridden ? "three-star" : "one-star" },
                (System.Collections.IEnumerable)NSGetterEvaluator.Evaluate(getter, ctx)!);
        }

        [Test]
        public void UnstampedGenericSlotKeepsItsDeclarationDefault()
        {
            ProjectData data = BuildGenericConstructorProjectData();
            var thing = UnstampThing(data);
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            Assert.IsTrue(client.TryGetVirtualClassChildValueId(thing.id, "Payload", out string? payloadId));
            Assert.IsNotNull(payloadId);
            Assert.AreEqual("from generic default", PayloadName(client.save.Get<NeoMemberClassWritable>("Thing")));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void UnstampedNullAndPartialClassesDoNotProjectDefaults(bool partial)
        {
            ProjectData data = BuildProjectData();
            var thing = UnstampThing(data);
            if (partial)
                ((ClassMember)data.members["thing-member"]).Payload = NeoMemberPayloadKind.Partial;
            else
                thing.value = null;
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            Assert.IsFalse(client.TryGetVirtualClassChildValueId(thing.id, "Count", out _));
        }

        [TestCase(NeoListKind.Ordered)]
        [TestCase(NeoListKind.Unordered)]
        public void VirtualCollectionEntriesRetainClosedGenericPlacements(NeoListKind kind)
        {
            ProjectData data = BuildUnorderedListProjectData("entry");
            ((ListMember)data.members["thing-items"]).ListKind = kind;
            var itemClass = SchemaClass("item-class", "Item", NeoMemberStorage.Save);
            itemClass.genericParams = new List<GenericParamDeclaration> { new() { id = "item-t", name = "T" } };
            itemClass.schema["Count"] = "item-count";
            data.classes[itemClass.id] = itemClass;
            data.members["item-count"] = new GenericMember
            {
                id = "item-count",
                name = "Count",
                kind = MemberKind.Generic,
                genericParamId = "item-t",
                defaultValue = new NullMemberValueBase { value = 5d }
            };
            data.members["thing-item"] = new ClassMember
            {
                id = "thing-item",
                name = "Item",
                kind = MemberKind.Class,
                DeclaredClassId = itemClass.id,
                Requirement = NeoMemberRequirementKind.Required,
                classArguments = new Dictionary<string, TypeBinding> { ["item-t"] = TestTypeBindings.Of(MemberKind.Int) }
            };
            var entry = ObjectValue("entry", itemClass.id);
            data.values[entry.id] = entry;
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            var list = client.save.Get<NeoMemberClassWritable>("Thing").Get<NeoMemberList>("Items");
            var child = list.Cast<NeoMemberClassWritable>().Single();
            Assert.IsTrue(client.TryInferMemberForValueId(child.value!.id, out Member? placement));
            Assert.That(((ClassMember)placement!).classArguments!["item-t"], Is.EqualTo(TestTypeBindings.Of(MemberKind.Int)));
            Assert.That(child.Get<NeoMemberIntWritable>("Count").value!.value, Is.EqualTo(5d));
        }

        [Test]
        public void SparseParentReplayDefersRequiredGenericCollectionChildrenUntilStoredFieldsApply()
        {
            ProjectData data = BuildUnorderedListProjectData("entry");
            ((ClassMember)data.members["thing-member"]).Storage = NeoMemberStorage.Inherit;
            var genericBase = SchemaClass("generic-base", "GenericBase", NeoMemberStorage.Save);
            genericBase.genericParams = new List<GenericParamDeclaration> { new() { id = "container-t", name = "T" } };
            genericBase.schema["Items"] = "thing-items";
            data.classes[genericBase.id] = genericBase;
            var thingClass = data.classes["thing-class"];
            thingClass.schema.Clear();
            thingClass.extendsClassId = genericBase.id;
            thingClass.extendsGenericBindings = new Dictionary<string, TypeBinding>
            {
                ["container-t"] = TestTypeBindings.Of(MemberKind.Int),
            };
            var itemClass = SchemaClass("item-class", "Item", NeoMemberStorage.Save);
            itemClass.genericParams = new List<GenericParamDeclaration> { new() { id = "item-t", name = "T" } };
            itemClass.schema["Count"] = "item-count";
            data.classes[itemClass.id] = itemClass;
            data.members["item-count"] = new GenericMember
            {
                id = "item-count",
                name = "Count",
                kind = MemberKind.Generic,
                genericParamId = "item-t",
            };
            data.members["thing-item"] = new ClassMember
            {
                id = "thing-item",
                name = "Item",
                kind = MemberKind.Class,
                DeclaredClassId = itemClass.id,
                Requirement = NeoMemberRequirementKind.Required,
                classArguments = new Dictionary<string, TypeBinding>
                {
                    ["item-t"] = TestTypeBindings.Open("generic-base", "container-t"),
                },
            };
            ((ListMember)data.members["thing-items"]).ListKind = NeoListKind.Ordered;
            data.values["entry"] = ObjectValue("entry", itemClass.id, new()
            {
                ["Count"] = "entry-count"
            });
            data.values["entry-count"] = new NumberMemberValue { id = "entry-count", value = 0 };
            data.values["stored-entry"] = ObjectValue("stored-entry", itemClass.id, new()
            {
                ["Count"] = "stored-count"
            });
            data.values["stored-count"] = new NumberMemberValue { id = "stored-count", value = 42 };
            data.values["stored-items"] = new ArrayMemberValue
            {
                id = "stored-items",
                value = new[] { "stored-entry" },
                genericBindings = TestTypeBindings.Stamp(("container-t", TestTypeBindings.Of(MemberKind.Int))),
            };
            var thingRow = (ObjectMemberValue)data.values["thing-instance"];
            thingRow.value!["Items"] = "stored-items";
            thingClass.requiredConstructorId = "nested-ctor";
            var argument = new FunctionArgumentTypeInfo { name = "seed", type = MemberKind.Int, required = true };
            data.constructors["nested-ctor"] = new ConstructorRecord
            {
                id = "nested-ctor",
                projectId = "p75-project",
                classId = thingClass.id,
                argumentTypes = new[] { argument },
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[]
                    {
                        ConstructorVariable("__this__", ClassType(thingClass.id)),
                        ConstructorVariable("__root__", ClassType("save-root-class")),
                        ConstructorVariable("__arg_0__", argument),
                    },
                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                    instructions = Array.Empty<Instruction>(),
                },
            };
            thingRow.instanceConstructorId = "nested-ctor";
            thingRow.constructorArgs = new()
            {
                ["__arg_0__"] = JToken.FromObject(42)
            };

            var holder = SchemaClass("holder-class", "Holder", NeoMemberStorage.Save);
            holder.schema["Nested"] = "thing-member";
            data.classes[holder.id] = holder;
            data.classes["save-root-class"].schema["Thing"] = "holder-member";
            data.members["holder-member"] = new ClassMember
            {
                id = "holder-member",
                name = "Holder",
                kind = MemberKind.Class,
                DeclaredClassId = holder.id,
                Requirement = NeoMemberRequirementKind.Required,
            };
            var holderRow = ObjectValue("holder-instance", holder.id, new()
            {
                ["Nested"] = "thing-instance"
            });
            holderRow.constructorArgs = new();
            holderRow.instanceConstructorId = null;
            data.values[holderRow.id] = holderRow;
            ((ObjectMemberValue)data.values["value-save"]).value!["Thing"] = holderRow.id;

            string saved;
            using (var client = NeoTestSaveStack.ClientFromSchema(data))
            {
                AssertCount(client);
                saved = client.SerializeSaveData();
            }
            using var reloaded = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            AssertCount(reloaded);

            static void AssertCount(NeoClient client)
            {
                var nested = client.save.Get<NeoMemberClassWritable>("Thing").Get<NeoMemberClassWritable>("Nested");
                var items = nested.Get<NeoMemberList>("Items");
                Assert.That(items.Count, Is.EqualTo(1));
                Assert.That(((NeoMemberClass)items[0]).Get<NeoMemberInt>("Count").value!.value, Is.EqualTo(42));
            }
        }

        [TestCase(NeoListKind.Ordered)]
        [TestCase(NeoListKind.Unordered)]
        public void UnstampedDefaultsRetainCollectionEntries(NeoListKind listKind)
        {
            ProjectData data = BuildUnorderedListProjectData();
            UnstampThing(data);
            ((ListMember)data.members["thing-items"]).ListKind = listKind;
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            Assert.IsTrue(client.TryGetVirtualClassChildValueId("thing-instance", "Items", out string? listId));
            if (listKind == NeoListKind.Unordered)
                Assert.AreEqual(2, client.GetUnorderedListEntryIds(listId!).Count);
            NeoMemberList items = client.save.Get<NeoMemberClassWritable>("Thing").Get<NeoMemberList>("Items");
            CollectionAssert.AreEquivalent(new[] { "A", "B" }, items.Cast<NeoMemberStringWritable>().Select(item => item.value!.value));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void UnstampedDefaultsResolveNestedClasses(bool computed)
        {
            ProjectData data = BuildNestedProjectData();
            UnstampThing(data);
            if (computed)
                ((IntMember)data.members["deep-count"]).defaultValue = ComputedIntInitializer(5);
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            Assert.AreEqual(5, client.save.Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberClassWritable>("Nested").Get<NeoMemberClassWritable>("Deep")
                .Get<NeoMemberIntWritable>("Count").value!.value);
        }

        private static ObjectMemberValue UnstampThing(ProjectData data)
        {
            var previous = (ObjectMemberValue)data.values["thing-instance"];
            var thing = ObjectValue(previous.id, previous.classId!, previous.value);
            thing.genericBindings = previous.genericBindings;
            data.values[thing.id] = thing;
            return thing;
        }

        [TestCase(200)]
        [TestCase(1000)]
        [Explicit("Measures indexed declaration projection and cached reads; run serially.")]
        public void UnstampedDeclarationDefaultScaling(int count)
        {
            ProjectData data = BuildUnorderedListProjectData();
            ObjectMemberValue thing = UnstampThing(data);
            thing.value!["Items"] = "many-items";
            data.values["many-items"] = new ArrayMemberValue { id = "many-items", value = Array.Empty<string>() };
            ((ListMember)data.members["thing-items"]).defaultValue = new ArrayMemberValueBase { value = Array.Empty<string>() };
            data.members["thing-item"] = new ClassMember
            {
                id = "thing-item",
                name = "Item",
                kind = MemberKind.Class,
                DeclaredClassId = "item-class",
            };
            data.classes["item-class"] = SchemaClass("item-class", "Item", NeoMemberStorage.Save);
            data.classes["item-class"].schema["Count"] = "item-count";
            data.members["item-count"] = new IntMember
            {
                id = "item-count",
                name = "Count",
                kind = MemberKind.Int,
                defaultValue = new NumberMemberValueBase { value = 1 },
            };
            for (int i = 0; i < count; i++)
            {
                ObjectMemberValue row = ObjectValue($"many-item-{i}", "item-class");
                row.containerId = "many-items";
                data.values[row.id] = row;
            }
            var timer = System.Diagnostics.Stopwatch.StartNew();
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            TestContext.WriteLine($"{count} unstamped roots load: {timer.Elapsed.TotalMilliseconds:F2} ms");
            Assert.IsTrue(client.TryGetVirtualClassChildValueId("many-item-0", "Count", out string? valueId));
            timer.Restart();
            for (int i = 0; i < 100000; i++)
            {
                client.TryGetVirtualClassChildValueId("many-item-0", "Count", out string? repeatedId);
                if (repeatedId != valueId)
                    Assert.Fail("Read changed the default id.");
            }
            TestContext.WriteLine($"100000 cached reads: {timer.Elapsed.TotalMilliseconds:F2} ms");
            Assert.IsTrue(client.TryGetValue(valueId!, out NumberMemberValue? value));
            Assert.AreEqual(1, value!.value);
        }

        [Test]
        public void UnstampedPartitionDefaultsAreRemovedOnUnload()
        {
            ProjectData data = BuildProjectData(1);
            ObjectMemberValue thing = UnstampThing(data);
            data.values.Remove(thing.id);
            const string partition = "world:thing-class";
            data.valuePartitions = NeoTestExport.Partitions(new Dictionary<string, JToken>
            {
                [partition] = new JObject { [thing.id] = JObject.FromObject(thing) },
            });
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            client.LoadValuePartition(partition);
            Assert.IsTrue(client.TryGetVirtualClassChildValueId(thing.id, "Count", out string? childId));
            Assert.IsTrue(client.TryGetValue<MemberValue>(childId!, out _));
            client.UnloadValuePartition(partition);
            Assert.IsFalse(client.TryGetVirtualClassChildValueId(thing.id, "Count", out _));
            Assert.IsFalse(client.TryGetValue<MemberValue>(childId!, out _));
            client.LoadValuePartition(partition);
            Assert.IsTrue(client.TryGetVirtualClassChildValueId(thing.id, "Count", out string? reloadedId));
            Assert.AreEqual(childId, reloadedId);
        }

        [Test]
        public void PlainDeclarationRootKeepsItsDirectBindingAndLiveUpdates()
        {
            ProjectData data = BuildProjectData();
            data.classes["save-root-class"].schema["Bound"] = "bound-member";
            data.members["bound-member"] = new DictionaryMember
            {
                id = "bound-member",
                name = "Bound",
                projectId = "p75-project",
                kind = MemberKind.Dictionary,
                entryMemberId = "thing-count",
                valueId = "bound-value",
                Storage = NeoMemberStorage.Save,
                defaultValue = new ObjectMemberValueBase { value = new Dictionary<string, string>() },
            };
            data.values["bound-value"] = new ObjectMemberValue
            {
                id = "bound-value",
                value = new Dictionary<string, string> { ["entry"] = "bound-entry" },
            };
            data.values["bound-entry"] = new NumberMemberValue { id = "bound-entry", value = 3 };
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            var dictionary = client.save.Get<NeoMemberDictionary>("Bound");
            Assert.AreEqual("bound-value", dictionary.value!.id);
            Assert.IsFalse(client.TryGetVirtualClassChildValueId("value-save", "Bound", out _));
            var incoming = JObject.Parse(client.SerializeSaveData());
            incoming["values"]!["bound-entry"] = JObject.FromObject(new NumberMemberValue { id = "bound-entry", value = 8 });
            client.ApplyExternalSaveContent(incoming.ToString());
            dictionary = client.save.Get<NeoMemberDictionary>("Bound");
            Assert.AreEqual("bound-value", dictionary.value!.id);
            Assert.AreEqual(8, ((NeoMemberIntWritable)dictionary["entry"]).value!.value);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SparseConstructorCapturesLaterSiblingArgument(bool unstamped)
        {
            ProjectData data = BuildGenericConstructorProjectData();
            AddSparsePayloadSibling(data);
            if (unstamped)
                data.values["zz-payload"] = ObjectValue("zz-payload", "payload-class");
            ConstructorRecord constructor = data.constructors["thing-ctor"];
            data.members["thing-payload"] = new ClassMember
            {
                id = "thing-payload",
                projectId = "p75-project",
                name = "Payload",
                kind = MemberKind.Class,
                DeclaredClassId = "payload-class",
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new ObjectMemberValueBase
                {
                    init = ReturnVariableInitializer("Payload", ClassType("payload-class"), constructor.action!.parameters, "__arg_0__"),
                },
            };
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            Assert.AreEqual("default", client.save.Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberClassWritable>("Payload").Get<NeoMemberStringWritable>("Name").value!.value);
            Assert.AreEqual("default", client.save.Get<NeoMemberClassWritable>("ZPayload")
                .Get<NeoMemberStringWritable>("Name").value!.value);
            int constructions = client.VirtualConstructionCount;
            client.save.Get<NeoMemberClassWritable>("ZPayload")
                .Get<NeoMemberStringWritable>("Name").Set("updated argument");
            Assert.AreEqual("default", client.save.Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberClassWritable>("Payload").Get<NeoMemberStringWritable>("Name").value!.value);
            Assert.AreEqual(constructions, client.VirtualConstructionCount);
            using var reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: client.SerializeSaveData());
            Assert.AreEqual("default", reopened.save.Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberClassWritable>("Payload").Get<NeoMemberStringWritable>("Name").value!.value);
        }

        [Test]
        public void VirtualTileDefaultsStayReadableWhileOnlyCellCanBeWritten()
        {
            ProjectData data = BuildProjectData();
            data.classes["thing-class"].system = new JObject { ["worldKind"] = "tile" };
            data.classes["thing-class"].schema["Cell"] = "tile-cell";
            data.members["tile-cell"] = new Vector2IntMember
            {
                id = "tile-cell",
                name = "Cell",
                kind = MemberKind.Vector2Int,
                defaultValue = new Vector2MemberValueBase { value = new NeoVector2Value { x = 0, y = 0 } },
            };
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            var tile = client.save.Get<NeoMemberClassWritable>("Thing");
            var cell = tile.Get<NeoMemberVector2IntWritable>("Cell");
            cell.Set(new UnityEngine.Vector2Int(2, 3));
            Assert.AreEqual(2, cell.value!.value!.x);
            var count = tile.Get<NeoMemberIntWritable>("Count");
            string before = client.SerializeSaveData();
            Assert.Throws<NeoPlacementValidationException>(() => count.Set(9));
            Assert.AreEqual(before, client.SerializeSaveData());
            Assert.AreEqual(5, count.value!.value);
        }

        [Test]
        public void ResettingVirtualTileShadowRestoresItsClassDefaults()
        {
            ProjectData data = BuildNestedProjectData();
            data.classes["nested-class"].system = new JObject { ["worldKind"] = "tile" };
            data.classes["nested-class"].schema["Cell"] = "tile-cell";
            data.members["tile-cell"] = new Vector2IntMember
            {
                id = "tile-cell",
                name = "Cell",
                kind = MemberKind.Vector2Int,
                defaultValue = new Vector2MemberValueBase { value = new NeoVector2Value { x = 0, y = 0 } },
            };
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            var tile = client.save.Get<NeoMemberClassWritable>("Thing").Get<NeoMemberClassWritable>("Nested");
            string id = tile.value!.id;
            string cellId = tile.Get<NeoMemberVector2IntWritable>("Cell").value!.id;
            Assert.IsFalse(client.values.ContainsKey(id));
            client.SetSaveValue(new ObjectMemberValue
            {
                id = id,
                classId = "nested-class",
                value = new Dictionary<string, string> { ["Cell"] = cellId },
            });
            Assert.IsTrue(client.saveValues.ContainsKey(id));
            var reset = new NeoWritePlan(client);
            reset.Remove(NeoValueOwnership.Save, id);
            Assert.DoesNotThrow(() => reset.Commit());
            Assert.IsFalse(client.saveValues.ContainsKey(id));
            tile = client.save.Get<NeoMemberClassWritable>("Thing").Get<NeoMemberClassWritable>("Nested");
            Assert.AreEqual(5, tile.Get<NeoMemberClassWritable>("Deep").Get<NeoMemberIntWritable>("Count").value!.value);
        }

        [Test]
        public void ReplayDefersComputedChildrenUnderAnAuthoredPlacementDefault()
        {
            // Implicit replay delegates content to the placement declaration,
            // whose rows are authored assets rather than the temporary Session
            // graph a constructor publishes. The deferral has to cover the
            // whole replay, not only rows replay just minted, or those authored
            // rows' computed leaves are materialized as literals and fail closed.
            ProjectData data = BuildProjectData(defaultCount: 1);
            var nestedClass = SchemaClass(
                "placement-nested-class", "PlacementNested", NeoMemberStorage.Save);
            nestedClass.schema["Computed"] = "placement-computed";
            data.classes[nestedClass.id] = nestedClass;
            data.members["placement-computed"] = new IntMember
            {
                id = "placement-computed",
                projectId = "p75-project",
                name = "Computed",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = ComputedIntInitializer(7),
            };
            data.classes["thing-class"].schema["Nested"] = "thing-nested";
            data.members["thing-nested"] = ClassPlacement(
                "thing-nested", "Nested", nestedClass.id, NeoMemberStorage.Save);

            var placement = (ClassMember)data.members["thing-member"];
            placement.defaultValue = new ObjectMemberValueBase
            {
                classId = "thing-class",
                value = new Dictionary<string, string>
                {
                    ["Count"] = "placement-count",
                    ["Nested"] = "placement-nested",
                },
            };
            data.values["placement-count"] = new NumberMemberValue
            {
                id = "placement-count",
                value = 5,
            };
            // Computed is deliberately absent: replay mints it.
            data.values["placement-nested"] = ObjectValue(
                "placement-nested", nestedClass.id);

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            Assert.AreEqual(7, client.save
                .Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberClassWritable>("Nested")
                .Get<NeoMemberIntWritable>("Computed").value!.value);
        }

        [Test]
        public void NestedReplayKeepsOuterTemporarySessionRowsAwaitingInitializers()
        {
            ProjectData data = BuildProjectData();
            var nestedClass = SchemaClass(
                "outer-nested-class", "OuterNested", NeoMemberStorage.Immutable | NeoMemberStorage.Session);
            nestedClass.schema["Computed"] = "outer-computed";
            var outerClass = SchemaClass(
                "outer-class", "Outer", NeoMemberStorage.Immutable | NeoMemberStorage.Save | NeoMemberStorage.Session);
            outerClass.schema["Nested"] = "outer-nested";
            outerClass.schema["Observed"] = "outer-observed";
            outerClass.constructorIds = new[] { "outer-ctor" };
            var innerClass = SchemaClass(
                "inner-class", "Inner", NeoMemberStorage.Save);
            innerClass.schema["Result"] = "inner-result";
            innerClass.constructorIds = new[] { "inner-ctor" };
            data.classes[nestedClass.id] = nestedClass;
            data.classes[outerClass.id] = outerClass;
            data.classes[innerClass.id] = innerClass;

            data.classes["save-root-class"].schema["Outer"] = "save-outer";
            data.classes["save-root-class"].schema["Inner"] = "save-inner";
            data.classes["session-root-class"].schema["Outer"] = "session-outer";
            data.classes["assets-root-class"].schema["Source"] = "assets-source";
            data.members["assets-source"] = ClassPlacement(
                "assets-source", "Source", outerClass.id, NeoMemberStorage.Immutable);
            data.members["save-outer"] = ClassPlacement(
                "save-outer", "Outer", outerClass.id, NeoMemberStorage.Save);
            data.members["save-inner"] = ClassPlacement(
                "save-inner", "Inner", innerClass.id, NeoMemberStorage.Save);
            data.members["session-outer"] = ClassPlacement(
                "session-outer",
                "Outer",
                outerClass.id,
                NeoMemberStorage.Session,
                NeoMemberRequirementKind.Optional);
            data.members["outer-nested"] = new ClassMember
            {
                id = "outer-nested",
                projectId = "p75-project",
                name = "Nested",
                kind = MemberKind.Class,
                DeclaredClassId = nestedClass.id,
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new ObjectMemberValueBase
                {
                    classId = nestedClass.id,
                    value = new Dictionary<string, string>(),
                },
            };
            data.members["outer-computed"] = new IntMember
            {
                id = "outer-computed",
                projectId = "p75-project",
                name = "Computed",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = ComputedIntInitializer(7),
            };
            data.members["outer-observed"] = new IntMember
            {
                id = "outer-observed",
                projectId = "p75-project",
                name = "Observed",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new NumberMemberValueBase { value = 0 },
            };
            data.members["inner-result"] = new IntMember
            {
                id = "inner-result",
                projectId = "p75-project",
                name = "Result",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new NumberMemberValueBase { value = 1 },
            };

            data.constructors["inner-ctor"] = new ConstructorRecord
            {
                id = "inner-ctor",
                projectId = "p75-project",
                classId = innerClass.id,
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[]
                    {
                        ConstructorVariable("__this__", ClassType(innerClass.id)),
                        ConstructorVariable("__root__", ClassType("__root__")),
                    },
                    typeInfo = new PrimitiveTypeInfo
                    {
                        type = MemberKind.Null,
                        required = true,
                    },
                    instructions = new Instruction[]
                    {
                        new FunctionCallInstruction
                        {
                            type = InstructionKind.FunctionCall,
                            call = ApplyBaseVariant(
                                PointerKeyOf(
                                    PointerKeyOf(
                                        PointerKeyOf(RootPointer(), "Session"),
                                        "Outer"),
                                    "Nested"),
                                nestedClass.id),
                        },
                    },
                },
            };

            var initialOuterArgument = new FunctionArgumentTypeInfo
            {
                name = "InitialOuter",
                type = MemberKind.Class,
                required = true,
                classId = outerClass.id,
            };
            data.constructors["outer-ctor"] = new ConstructorRecord
            {
                id = "outer-ctor",
                projectId = "p75-project",
                classId = outerClass.id,
                argumentTypes = new[] { initialOuterArgument },
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[]
                    {
                        ConstructorVariable("__this__", ClassType(outerClass.id)),
                        ConstructorVariable("__root__", ClassType("__root__")),
                        ConstructorVariable("__arg_0__", initialOuterArgument),
                    },
                    typeInfo = new PrimitiveTypeInfo
                    {
                        type = MemberKind.Null,
                        required = true,
                    },
                    instructions = new Instruction[]
                    {
                        AssignClass(
                            PointerKeyOf(
                                PointerKeyOf(RootPointer(), "Session"),
                                "Outer"),
                            CloneClass(
                                PointerKeyOf(PointerKeyOf(RootPointer(), "Assets"), "Source"),
                                outerClass.id),
                            outerClass.id,
                            WritabilityKind.Session),
                        new AssignInstruction
                        {
                            type = InstructionKind.Assign,
                            target = new WriteTarget
                            {
                                pointer = PointerKeyOf(
                                    new VariablePointer
                                    {
                                        type = PointerKind.Variable,
                                        variableId = "__this__",
                                    },
                                    "Observed"),
                                typeInfo = IntTypeInfo(),
                                writability = WritabilityKind.Session,
                            },
                            operatorValue = "=",
                            pointer = PointerKeyOf(
                                PointerKeyOf(
                                    PointerKeyOf(RootPointer(), "Save"),
                                    "Inner"),
                                "Result"),
                        },
                        AssignClass(
                            PointerKeyOf(
                                PointerKeyOf(RootPointer(), "Session"),
                                "Outer"),
                            new VariablePointer
                            {
                                type = PointerKind.Variable,
                                variableId = "__arg_0__",
                            },
                            outerClass.id,
                            WritabilityKind.Session),
                    },
                },
            };

            // Replay Outer first. Its constructor publishes a sparse source clone,
            // then reads Inner and restores the durable Session reference.
            // Applying Base inside Inner constructs a wrapper for that clone's
            // Nested row; Base is already selected, so the application is a no-op.
            var outer = ObjectValue("aaa-outer", outerClass.id);
            outer.instanceConstructorId = "outer-ctor";
            outer.constructorArgs = new Dictionary<string, JToken?>
            {
                ["__arg_0__"] = "session-outer-initial",
            };
            var inner = ObjectValue("zzz-inner", innerClass.id);
            inner.instanceConstructorId = "inner-ctor";
            inner.constructorArgs = new Dictionary<string, JToken?>();
            data.values[outer.id] = outer;
            data.values[inner.id] = inner;
            // The stored source has a constructor recipe and a durable Nested
            // spine. Computed is supplied virtually by its declaration.
            var source = ObjectValue(
                "bbb-source",
                outerClass.id,
                new Dictionary<string, string> { ["Nested"] = "source-nested" });
            source.instanceConstructorId = "outer-ctor";
            source.constructorArgs = new Dictionary<string, JToken?>
            {
                ["__arg_0__"] = "session-outer-initial",
            };
            data.values[source.id] = source;
            data.values["source-nested"] = ObjectValue("source-nested", nestedClass.id);
            ((ObjectMemberValue)data.values["value-assets"]).value!["Source"] = source.id;
            data.values["session-outer-initial"] = ObjectValue(
                "session-outer-initial",
                outerClass.id,
                new Dictionary<string, string>
                {
                    ["Nested"] = "session-outer-initial-nested",
                    ["Observed"] = "session-outer-initial-observed",
                });
            data.values["session-outer-initial-nested"] = ObjectValue(
                "session-outer-initial-nested",
                nestedClass.id,
                new Dictionary<string, string>
                {
                    ["Computed"] = "session-outer-initial-computed",
                });
            data.values["session-outer-initial-computed"] =
                new NumberMemberValue
                {
                    id = "session-outer-initial-computed",
                    value = 0,
                };
            data.values["session-outer-initial-observed"] =
                new NumberMemberValue
                {
                    id = "session-outer-initial-observed",
                    value = 0,
                };
            var saveRoot = (ObjectMemberValue)data.values["value-save"];
            saveRoot.value!["Outer"] = outer.id;
            saveRoot.value["Inner"] = inner.id;
            ((ObjectMemberValue)data.values["value-session"]).value!["Outer"] =
                "session-outer-initial";

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);

            Assert.AreEqual(
                1d,
                client.save.Get<NeoMemberClassWritable>("Outer")
                    .Get<NeoMemberIntWritable>("Observed").value!.value);
            Assert.AreEqual(
                7d,
                client.save.Get<NeoMemberClassWritable>("Outer")
                    .Get<NeoMemberClassWritable>("Nested")
                    .Get<NeoMemberIntWritable>("Computed").value!.value);
            Assert.AreEqual(
                1d,
                client.save.Get<NeoMemberClassWritable>("Inner")
                    .Get<NeoMemberIntWritable>("Result").value!.value);
            Assert.AreEqual(
                "session-outer-initial",
                client.session.Get<NeoMemberClassWritable>("Outer").value!.id);
        }

        [Test]
        public void SparseInitializerReadsALaterSharedCatalogOverrideOfAnAbstractGetter()
        {
            ProjectData data = BuildProjectData();
            var baseClass = SchemaClass("catalog-base", "CatalogBase", NeoMemberStorage.Immutable);
            baseClass.schema["Down"] = "catalog-down-getter";
            var concrete = SchemaClass("catalog-concrete", "CatalogConcrete", NeoMemberStorage.Immutable);
            concrete.extendsClassId = baseClass.id;
            concrete.schema["Down"] = "catalog-down-value";
            data.classes[baseClass.id] = baseClass;
            data.classes[concrete.id] = concrete;
            data.members["catalog-down-getter"] = new NSPropertyMember
            {
                id = "catalog-down-getter",
                projectId = "p75-project",
                name = "Down",
                kind = MemberKind.NSProperty,
                Modifier = NeoMemberModifierKind.Abstract,
                returnTypeInfo = IntTypeInfo(),
            };
            data.members["catalog-down-value"] = new IntMember
            {
                id = "catalog-down-value",
                projectId = "p75-project",
                name = "Down",
                kind = MemberKind.Int,
                extendsMemberId = "catalog-down-getter",
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new NumberMemberValueBase { value = 42 },
            };
            data.members["catalog-member"] = new ClassMember
            {
                id = "catalog-member",
                projectId = "p75-project",
                name = "Catalog",
                kind = MemberKind.Class,
                DeclaredClassId = baseClass.id,
                Requirement = NeoMemberRequirementKind.Required,
                Storage = NeoMemberStorage.Immutable,
            };
            data.classes["assets-root-class"].schema["Catalog"] = "catalog-member";
            var catalog = ObjectValue("zz-catalog", concrete.id);
            catalog.instanceConstructorId = null;
            catalog.constructorArgs = new Dictionary<string, JToken?>();
            data.values[catalog.id] = catalog;
            ((ObjectMemberValue)data.values["value-assets"]).value!["Catalog"] = catalog.id;
            ((IntMember)data.members["thing-count"]).defaultValue = new NumberMemberValueBase
            {
                init = new InitializerBody
                {
                    code = "root.Assets.Catalog.Down",
                    compiled = new FunctionWithReturnType
                    {
                        compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                        parameters = new[] { ConstructorVariable("__this__", ClassType("thing-class")), ConstructorVariable("__root__", ClassType("__root__")) },
                        typeInfo = IntTypeInfo(),
                        instructions = new Instruction[]
                        {
                            new ReturnInstruction
                            {
                                type = InstructionKind.Return,
                                pointer = new CallGetterPointer
                                {
                                    type = PointerKind.CallGetter, memberId = "catalog-down-getter",
                                    receiver = CallReceiver.Instance(PointerKeyOf(PointerKeyOf(RootPointer(), "Assets"), "Catalog")),
                                },
                            },
                        },
                    },
                },
            };
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            Assert.AreEqual(42d, client.save.Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberIntWritable>("Count").value!.value);
        }

        [Test]
        public void ConstructingWithARowBackedArgumentRecordsItsIdNotItsContents()
        {
            // P75 §4 — creation data is a recipe, so a row-backed argument is
            // recorded as the row it names. Every argument reaches the stamp
            // already marshalled into the evaluator's own record shape, which
            // carries no id of its own; serializing that shape stores the
            // row's CONTENTS instead, and replay then rebuilds the instance
            // from a payload map rather than from the row the caller passed.
            ProjectData data = BuildProjectData();
            var holderClass = SchemaClass(
                "holder-class", "Holder", NeoMemberStorage.Session);
            holderClass.constructorIds = new[] { "holder-ctor" };
            data.classes[holderClass.id] = holderClass;
            var argument = new FunctionArgumentTypeInfo
            {
                name = "held",
                type = MemberKind.Class,
                classId = "thing-class",
                required = true,
            };
            data.constructors["holder-ctor"] = new ConstructorRecord
            {
                id = "holder-ctor",
                projectId = "p75-project",
                classId = holderClass.id,
                argumentTypes = new[] { argument },
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[]
                    {
                        ConstructorVariable("__this__", ClassType(holderClass.id)),
                        ConstructorVariable("__root__", ClassType("save-root-class")),
                        ConstructorVariable("__arg_0__", argument),
                    },
                    typeInfo = new PrimitiveTypeInfo
                    {
                        type = MemberKind.Null,
                        required = true,
                    },
                    instructions = Array.Empty<Instruction>(),
                },
            };

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            using var held = new HeldThingValue(
                client, client.save.Get<NeoMemberClassWritable>("Thing"));
            NeoMemberClassWritable holder =
                NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                    client,
                    holderClass.id,
                    "holder-ctor",
                    new[] { new NeoDeclaredConstructorArgument("held", held) });

            JToken? recorded = holder.value!.constructorArgs!["__arg_0__"];
            Assert.AreEqual(JTokenType.String, recorded!.Type);
            Assert.AreEqual("thing-instance", recorded.Value<string>());
        }

        [TestCase(false)]
        [TestCase(true)]
        [TestCase(false, true)]
        [TestCase(false, false, MemberKind.List)]
        [TestCase(false, false, MemberKind.Dictionary)]
        [TestCase(false, false, MemberKind.Class, true)]
        [TestCase(false, false, MemberKind.List, true)]
        [TestCase(false, false, MemberKind.Dictionary, true)]
        [TestCase(false, false, MemberKind.Class, true, true)]
        public void SavingConstructorOnlyArgumentsPreservesSharedDependencies(
            bool clone, bool trackedPatch = false, MemberKind argumentKind = MemberKind.Class, bool detachClone = false,
            bool detachByImport = false)
        {
            var data = BuildProjectData();
            data.classes["thing-class"].allowedStorage = NeoMemberStorage.Inherit;
            data.members["transient-count"] = new IntMember
            {
                id = "transient-count",
                name = "Transient",
                kind = MemberKind.Int,
                Storage = NeoMemberStorage.Session,
                defaultValue = new NumberMemberValueBase { value = 0 },
            };
            data.classes["thing-class"].schema["Transient"] = "transient-count";
            data.members["config-item"] = new StringMember { id = "config-item", name = "Item", kind = MemberKind.String };
            data.members["config-items"] = new ListMember
            {
                id = "config-items",
                name = "Items",
                kind = MemberKind.List,
                ListKind = NeoListKind.Unordered,
                entryMemberId = "config-item",
                defaultValue = new ArrayMemberValueBase { value = Array.Empty<string>() },
            };
            data.classes["thing-class"].schema["Items"] = "config-items";
            var holderClass = new NeoSchemaClass
            {
                id = "recipe-holder",
                name = "RecipeHolder",
                projectId = "p75-project",
                schema = new Dictionary<string, string>(),
                constructorIds = new[] { "recipe-ctor" },
            };
            data.classes[holderClass.id] = holderClass;
            var argument = new FunctionArgumentTypeInfo
            {
                name = "config",
                type = argumentKind,
                classId = "thing-class",
                required = true,
                entryTypeInfo = argumentKind == MemberKind.Class ? null : ClassType("thing-class"),
            };
            var literal = new FunctionArgumentTypeInfo { name = "text", type = MemberKind.String, required = true };
            data.constructors["recipe-ctor"] = new ConstructorRecord
            {
                id = "recipe-ctor",
                projectId = "p75-project",
                classId = holderClass.id,
                argumentTypes = new[] { argument, literal },
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[]
                    {
                        ConstructorVariable("__this__", ClassType(holderClass.id)),
                        ConstructorVariable("__root__", ClassType("save-root-class")),
                        ConstructorVariable("__arg_0__", argument),
                        ConstructorVariable("__arg_1__", literal),
                    },
                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                    instructions = Array.Empty<Instruction>(),
                },
            };
            foreach (var key in new[] { "First", "Second" })
            {
                data.members[key] = new ClassMember { id = key, kind = MemberKind.Class, DeclaredClassId = holderClass.id, name = key };
                data.classes["save-root-class"].schema[key] = key;
            }
            string saved, configId, argumentId;
            data.metadata = new ProjectExportMetadata
            {
                schemaVersion = NeoProjectExportContract.CurrentSchemaVersion,
                projectId = data.project.id,
                versionId = "unit-test-version",
            };
            data.internalRecordRelations = new Dictionary<string, InternalRecordRelation>();
            data.variantFolders = new Dictionary<string, VariantFolderRecord>();
            var stack = trackedPatch ? NeoTestSaveStack.Create(JObject.FromObject(data).ToString()) : null;
            using (var client = stack?.Load() ?? NeoTestSaveStack.ClientFromSchema(data))
            {
                var baseline = (JObject)JObject.Parse(client.SerializeSaveData())["values"]!;
                using var config = NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                    client, "thing-class", null, Array.Empty<NeoDeclaredConstructorArgument>());
                configId = config.value!.id;
                argumentId = argumentKind == MemberKind.Class ? configId : "config-collection";
                config.Get<NeoMemberIntWritable>("Count").Set(42);
                config.Get<NeoMemberIntWritable>("Transient").Set(9);
                client.SetWritableValue(NeoValueOwnership.Session, new StringMemberValue
                {
                    id = "retained-list-entry",
                    value = "unordered input",
                    containerId = config.Get<NeoMemberListWritable>("Items").value!.id,
                });
                using var reference = new HeldThingValue(client, config);
                if (argumentKind == MemberKind.List)
                    client.SetWritableValue(NeoValueOwnership.Session,
                        new ArrayMemberValue { id = argumentId, value = new[] { configId } });
                else if (argumentKind == MemberKind.Dictionary)
                    client.SetWritableValue(NeoValueOwnership.Session,
                        new ObjectMemberValue { id = argumentId, value = new Dictionary<string, string> { ["entry"] = configId } });
                client.SetWritableValue(NeoValueOwnership.Session, new StringMemberValue { id = "literal-row", value = "not a dependency" });
                var root = ObjectValue("value-save", "save-root-class", new Dictionary<string, string> { ["Thing"] = "thing-instance" });
                foreach (var key in new[] { "First", "Second" })
                {
                    using var holder = argumentKind == MemberKind.Class
                        ? NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(client, holderClass.id, "recipe-ctor",
                            new[] { new NeoDeclaredConstructorArgument("config", reference), new NeoDeclaredConstructorArgument("text", "literal-row") })
                        : null;
                    string holderId = holder?.value!.id ?? key + "-holder";
                    if (holder is null)
                    {
                        var recipe = ObjectValue(holderId, holderClass.id, new Dictionary<string, string>());
                        recipe.instanceConstructorId = "recipe-ctor";
                        recipe.constructorArgs = new Dictionary<string, JToken?>
                        {
                            ["__arg_0__"] = argumentId,
                            ["__arg_1__"] = "literal-row",
                        };
                        client.SetWritableValue(NeoValueOwnership.Session, recipe);
                    }
                    string id = clone
                        ? client.CloneOwnedValueReferenceForNewParent(NeoValueOwnership.Save, NeoValueOwnership.Session, holderId, data.members[key])
                        : client.ImportValueReference(NeoValueOwnership.Save, holderId, out _);
                    root.value![key] = id;
                    Assert.AreEqual(argumentId, client.saveValues[id].constructorArgs!["__arg_0__"]!.Value<string>());
                }
                client.SetSaveValue(root);
                if (detachClone)
                {
                    using var storedClient = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: client.SerializeSaveData());
                    var storedRoot = (ObjectMemberValue)storedClient.CloneRowForWrite(storedClient.save.value!);
                    string detached = detachByImport
                        ? storedClient.ImportValueReference(NeoValueOwnership.Session, storedRoot.value!["First"])
                        : storedClient.CloneValueReference(storedRoot.value!["First"], NeoValueOwnership.Save);
                    storedRoot.value.Remove("First");
                    storedRoot.value.Remove("Second");
                    storedClient.SetSaveValue(storedRoot);
                    storedClient.RunGarbageCollector();
                    Assert.IsFalse(storedClient.saveValues.ContainsKey(configId), "Detached Session dependencies must not keep unrelated Save rows alive.");
                    Assert.IsTrue(storedClient.TryGetValue(NeoValueOwnership.Session, configId, out ObjectMemberValue? retained));
                    Assert.IsTrue(storedClient.TryGetValue(NeoValueOwnership.Session, retained!.value!["Count"], out NumberMemberValue? retainedCount));
                    Assert.AreEqual(42, retainedCount!.value);
                    Assert.DoesNotThrow(() => storedClient.CloneValueReference(detached, NeoValueOwnership.Session));
                    return;
                }
                client.RunGarbageCollector();
                Assert.IsTrue(client.saveValues.ContainsKey(configId), "Constructor-only inputs must survive without an owning field.");
                Assert.IsTrue(client.saveValues.ContainsKey("retained-list-entry"), "Unordered inputs need their container memberships retained.");
                Assert.IsFalse(client.saveValues.ContainsKey("literal-row"), "String arguments remain literals.");
                saved = client.SerializeSaveData();
                Assert.IsNull(JObject.Parse(saved)["values"]![configId]!["value"]!["Transient"]);
                Assert.AreEqual(9, config.Get<NeoMemberIntWritable>("Transient").value!.value,
                    "Serialization must not reset live Session state.");
                if (stack is not null)
                {
                    var build = typeof(NeoSaveSynchronizer).GetMethod("BuildPendingPatch",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                    var patch = (NeoSavePatch)build.Invoke(stack.Synchronizer, new object?[]
                    {
                        baseline, JObject.Parse(saved)["values"], null,
                        new Dictionary<string, string?>(), new Dictionary<string, string?>(),
                        stack.Synchronizer.TakeDirtyRecords(), null, null, null, null, null,
                    })!;
                    Assert.IsTrue(patch.changes.OfType<GameSaveValueReplaceChange>().Any(change => change.valueId == configId),
                        "Tracked live patches must include retained constructor inputs.");
                    string countId = ((ObjectMemberValue)client.saveValues[configId]).value!["Count"];
                    Assert.IsTrue(patch.changes.OfType<GameSaveValueReplaceChange>().Any(change => change.valueId == countId));
                }
                root.value!.Remove("First");
                client.SetSaveValue(root);
                client.RunGarbageCollector();
                Assert.IsTrue(client.saveValues.ContainsKey(configId), "Removing one recipe must not delete another recipe's shared input.");
            }
            using var reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            foreach (var key in new[] { "First", "Second" })
                Assert.AreEqual(argumentId, reopened.save.Get<NeoMemberClassWritable>(key).value!.constructorArgs!["__arg_0__"]!.Value<string>());
            Assert.IsTrue(reopened.TryGetValue(configId, out ObjectMemberValue? storedConfig));
            Assert.IsTrue(reopened.TryGetValue(storedConfig!.value!["Count"], out NumberMemberValue? count));
            Assert.AreEqual(42, count!.value);
            using var restored = new NeoMemberClassWritable(reopened,
                new ClassMember { id = "restored-config", kind = MemberKind.Class, DeclaredClassId = "thing-class" }, configId, NeoValueOwnership.Save);
            Assert.AreEqual(0, restored.Get<NeoMemberIntWritable>("Transient").value!.value);
            Assert.IsTrue(reopened.TryGetValue("retained-list-entry", out StringMemberValue? listEntry));
            Assert.AreEqual("unordered input", listEntry!.value);
        }

        public enum OwnerRemoval
        {
            /// <summary>A field write replaces the owner.</summary>
            Replace,
            /// <summary>A tile despawn drops the owner and what it owns.</summary>
            Despawn,
            /// <summary>The owner is unlinked and left to the collector.</summary>
            Unlink,
        }

        /// <summary>
        /// Neowyn's pickaxe builds <c>new InventoryItemStack(item, 1, target.Data)</c>
        /// and then despawns <c>target</c>, whose removal takes its owned
        /// <c>Data</c> row with it. The stack's recipe still names that row,
        /// so it must outlive its owner; otherwise the save stores a stack
        /// that no load can replay.
        /// </summary>
        [Test]
        public void RecipeKeepsAnInputItsOwnerRemoves([Values] OwnerRemoval removal, [Values] bool recipeSavedFirst)
        {
            var data = BuildProjectData();
            var placedClass = SchemaClass("placed-class", "Placed", NeoMemberStorage.Save);
            placedClass.schema["Data"] = "placed-data";
            data.classes[placedClass.id] = placedClass;
            data.members["placed-data"] = new ClassMember
            {
                id = "placed-data",
                projectId = "p75-project",
                name = "Data",
                kind = MemberKind.Class,
                DeclaredClassId = "thing-class",
                Storage = NeoMemberStorage.Save,
            };
            data.members["placed-member"] = new ClassMember
            {
                id = "placed-member",
                projectId = "p75-project",
                name = "Placed",
                kind = MemberKind.Class,
                DeclaredClassId = placedClass.id,
                Storage = NeoMemberStorage.Save,
            };
            data.classes["save-root-class"].schema["Placed"] = "placed-member";
            var holderClass = SchemaClass("recipe-holder", "RecipeHolder", NeoMemberStorage.Inherit);
            holderClass.constructorIds = new[] { "recipe-ctor" };
            data.classes[holderClass.id] = holderClass;
            var argument = new FunctionArgumentTypeInfo
            {
                name = "config",
                type = MemberKind.Class,
                classId = "thing-class",
                required = true,
            };
            data.constructors["recipe-ctor"] = new ConstructorRecord
            {
                id = "recipe-ctor",
                projectId = "p75-project",
                classId = holderClass.id,
                argumentTypes = new[] { argument },
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[]
                    {
                        ConstructorVariable("__this__", ClassType(holderClass.id)),
                        ConstructorVariable("__root__", ClassType("save-root-class")),
                        ConstructorVariable("__arg_0__", argument),
                    },
                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                    instructions = Array.Empty<Instruction>(),
                },
            };
            data.members["recipe-member"] = new ClassMember
            {
                id = "recipe-member",
                projectId = "p75-project",
                name = "Recipe",
                kind = MemberKind.Class,
                DeclaredClassId = holderClass.id,
            };
            data.classes["save-root-class"].schema["Recipe"] = "recipe-member";

            string saved, inputId;
            using (var client = NeoTestSaveStack.ClientFromSchema(data))
            {
                // A runtime Save row that owns the input in its Data field.
                using var placed = NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                    client, placedClass.id, null, Array.Empty<NeoDeclaredConstructorArgument>());
                NeoGeneratedTypesSupport.SetValue(client.save, "Placed",
                    NeoGeneratedTypesSupport.ValueReference(new PlacedValue(client, placed)));
                var owner = client.save.Get<NeoMemberClassWritable>("Placed");
                string ownerId = owner.value!.id;
                using var input = NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                    client, "thing-class", null, Array.Empty<NeoDeclaredConstructorArgument>());
                input.Get<NeoMemberIntWritable>("Count").Set(42);
                NeoGeneratedTypesSupport.SetValue(owner, "Data",
                    NeoGeneratedTypesSupport.ValueReference(new HeldThingValue(client, input)));
                using var owned = new HeldThingValue(client, owner.Get<NeoMemberClassWritable>("Data"));
                inputId = owned.valueId!;
                Assert.IsTrue(client.saveValues.ContainsKey(inputId));

                using var recipe = NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                    client, holderClass.id, "recipe-ctor",
                    new[] { new NeoDeclaredConstructorArgument("config", owned) });
                Assert.AreEqual(inputId, recipe.value!.constructorArgs!["__arg_0__"]!.Value<string>());
                using var recipeValue = new RecipeHolderValue(client, recipe);
                if (recipeSavedFirst)
                    NeoGeneratedTypesSupport.SetValue(client.save, "Recipe",
                        NeoGeneratedTypesSupport.ValueReference(recipeValue));

                var root = (ObjectMemberValue)client.CloneRowForWrite(client.save.value!);
                root.value!.Remove("Placed");
                switch (removal)
                {
                    case OwnerRemoval.Replace:
                        using (var replacement = NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                            client, placedClass.id, null, Array.Empty<NeoDeclaredConstructorArgument>()))
                            NeoGeneratedTypesSupport.SetValue(client.save, "Placed",
                                NeoGeneratedTypesSupport.ValueReference(new PlacedValue(client, replacement)));
                        break;
                    case OwnerRemoval.Despawn:
                        // NeoTileGridPrimitive.RemoveMemberRow's write.
                        var plan = new NeoWritePlan(client);
                        plan.Set(NeoValueOwnership.Save, root);
                        client.StageOwnedRemoval(plan, NeoValueOwnership.Save, ownerId,
                            client.TryInferMemberForValueId(ownerId, out var member) ? member : null);
                        plan.Commit();
                        break;
                    case OwnerRemoval.Unlink:
                        client.SetSaveValue(root);
                        break;
                }
                client.RunGarbageCollector();
                Assert.IsFalse(client.saveValues.ContainsKey(ownerId), "The owner itself still goes.");

                if (!recipeSavedFirst)
                    NeoGeneratedTypesSupport.SetValue(client.save, "Recipe",
                        NeoGeneratedTypesSupport.ValueReference(recipeValue));
                client.RunGarbageCollector();
                saved = client.SerializeSaveData();
            }

            using var reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            Assert.IsNotNull(JObject.Parse(saved)["values"]![inputId],
                "A saved recipe must carry the input its constructor arguments name.");
            var restored = reopened.save.Get<NeoMemberClassWritable>("Recipe");
            Assert.AreEqual(inputId, restored.value!.constructorArgs!["__arg_0__"]!.Value<string>());
            Assert.IsTrue(reopened.TryGetValue(inputId, out ObjectMemberValue? storedInput));
            Assert.IsTrue(reopened.TryGetValue(storedInput!.value!["Count"], out NumberMemberValue? count));
            Assert.AreEqual(42, count!.value);
        }

        private sealed class PlacedValue : NeoGeneratedClassValue
        {
            internal PlacedValue(NeoClient client, NeoMemberClassWritable node)
                : base(client, node, "placed-class", isReadOnly: false, inheritedStorageOwnership: NeoValueOwnership.Save)
            {
            }
        }

        private sealed class RecipeHolderValue : NeoGeneratedClassValue
        {
            internal RecipeHolderValue(NeoClient client, NeoMemberClassWritable node)
                : base(client, node, "recipe-holder", isReadOnly: false, inheritedStorageOwnership: NeoValueOwnership.Session)
            {
            }
        }

        [Test]
        public void SavingGenericConstructorArgumentRetainsItsResolvedClassInput()
        {
            var data = BuildGenericConstructorProjectData();
            string saved;
            using (var client = NeoTestSaveStack.ClientFromSchema(data))
            {
                client.SetWritableValue(NeoValueOwnership.Session, new StringMemberValue { id = "runtime-name", value = "retained" });
                client.SetWritableValue(NeoValueOwnership.Session,
                    ObjectValue("runtime-payload", "payload-class", new Dictionary<string, string> { ["Name"] = "runtime-name" }));
                var root = (ObjectMemberValue)client.CloneRowForWrite(data.values["thing-instance"]);
                root.constructorArgs!["__arg_0__"] = "runtime-payload";
                client.SetSaveValue(root);
                client.RunGarbageCollector();
                saved = client.SerializeSaveData();
            }
            using var reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            Assert.AreEqual("runtime-payload", reopened.save.Get<NeoMemberClassWritable>("Thing")
                .value!.constructorArgs!["__arg_0__"]!.Value<string>());
            Assert.IsTrue(reopened.TryGetValue("runtime-name", out StringMemberValue? name));
            Assert.AreEqual("retained", name!.value);
        }

        private sealed class HeldThingValue : NeoGeneratedClassValue
        {
            internal HeldThingValue(NeoClient client, NeoMemberClassWritable node)
                : base(
                    client,
                    node,
                    "thing-class",
                    isReadOnly: false,
                    inheritedStorageOwnership: NeoValueOwnership.Save)
            {
            }
        }

        [Test]
        public void SparseConstructorDependencyCycleStillFailsClosed()
        {
            ProjectData data = BuildGenericConstructorProjectData();
            AddSparsePayloadSibling(data);
            var sibling = (ObjectMemberValue)data.values["zz-payload"];
            sibling.instanceConstructorId = "payload-ctor";
            sibling.constructorArgs = new Dictionary<string, JToken?> { ["__arg_0__"] = "thing-instance" };
            var argument = new FunctionArgumentTypeInfo { name = "Other", type = MemberKind.Class, classId = "thing-class", required = true };
            data.classes["payload-class"].constructorIds = new[] { "payload-ctor" };
            data.constructors["payload-ctor"] = new ConstructorRecord
            {
                id = "payload-ctor",
                projectId = "p75-project",
                classId = "payload-class",
                argumentTypes = new[] { argument },
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[] { ConstructorVariable("__this__", ClassType("payload-class")), ConstructorVariable("__root__", ClassType("save-root-class")), ConstructorVariable("__arg_0__", argument) },
                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                    instructions = Array.Empty<Instruction>(),
                },
            };
            Exception error = Assert.Throws<InvalidOperationException>(() => NeoTestSaveStack.ClientFromSchema(data))!;
            StringAssert.Contains("Sparse constructor dependency cycle: ", error.ToString());
            // The message names the path that led back to the root.
            StringAssert.Contains(" -> ", error.ToString());
        }

        [Test]
        public void ArgumentReadOfTheCurrentlyReplayingRootUsesItsPartialThis()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(BuildProjectData());
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            typeof(NeoClient).GetField("isReplayingVirtualInstance", flags)!.SetValue(client, true);
            typeof(NeoClient).GetField("replayingVirtualInstanceRootId", flags)!.SetValue(client, "thing-instance");
            object constructing = typeof(NeoClient).GetField("replayingVirtualRootIds", flags)!.GetValue(client)!;
            constructing.GetType().GetMethod("Enter", flags)!.Invoke(constructing, new object[] { client, client.ResolveValueRow("thing-instance")! });
            ((Dictionary<string, HashSet<string>>)typeof(NeoClient).GetField("virtualValueIdsByRoot", flags)!.GetValue(client)!).Remove("thing-instance");
            Assert.DoesNotThrow(() => typeof(NeoClient).GetMethod("EnsureVirtualReplayArgumentReady", flags)!.Invoke(client, new object[] { "thing-instance" }));
        }

        [Test]
        public void NestedSparseRootWhoseIdSortsFirstRetainsItsOwnPlacementIndex()
        {
            ProjectData data = BuildNestedProjectData();
            var nested = ObjectValue("aaa-nested", "nested-class");
            nested.instanceConstructorId = null;
            nested.constructorArgs = new Dictionary<string, JToken?>();
            data.values[nested.id] = nested;
            ((ObjectMemberValue)data.values["thing-instance"]).value!["Nested"] = nested.id;
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            var count = client.save.Get<NeoMemberClassWritable>("Thing").Get<NeoMemberClassWritable>("Nested")
                .Get<NeoMemberClassWritable>("Deep").Get<NeoMemberIntWritable>("Count");
            Assert.AreEqual(5d, count.value!.value);
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var placements = (System.Collections.IDictionary)typeof(NeoClient).GetField("virtualClassPlacementByChildId", flags)!.GetValue(client)!;
            object placement = placements[count.value.id]!;
            Assert.AreEqual(nested.id, placement.GetType().GetField("rootId", flags | System.Reflection.BindingFlags.Public)!.GetValue(placement));
        }

        private static void AddSparsePayloadSibling(ProjectData data)
        {
            data.classes["save-root-class"].schema["ZPayload"] = "sibling-payload";
            data.members["sibling-payload"] = new ClassMember
            {
                id = "sibling-payload",
                projectId = "p75-project",
                name = "ZPayload",
                kind = MemberKind.Class,
                DeclaredClassId = "payload-class",
                Requirement = NeoMemberRequirementKind.Required,
                Storage = NeoMemberStorage.Save,
            };
            var sibling = ObjectValue("zz-payload", "payload-class");
            sibling.instanceConstructorId = null;
            sibling.constructorArgs = new Dictionary<string, JToken?>();
            data.values[sibling.id] = sibling;
            ((ObjectMemberValue)data.values["value-save"]).value!["ZPayload"] = sibling.id;
            ((ObjectMemberValue)data.values["thing-instance"]).constructorArgs!["__arg_0__"] = sibling.id;
        }

        [TestCase(NeoValueOwnership.Save, false)]
        [TestCase(NeoValueOwnership.Save, true)]
        [TestCase(NeoValueOwnership.Session, false)]
        [TestCase(NeoValueOwnership.Session, true)]
        public void FirstLeafOverrideDoesNotReplayUnrelatedDefaults(NeoValueOwnership storage, bool selection)
        {
            ProjectData data = BuildProjectData();
            data.classes["save-root-class"].schema.Clear();
            ((ObjectMemberValue)data.values["value-save"]).value!.Clear();
            data.classes["assets-root-class"].schema["Thing"] = "thing-member";
            ((ObjectMemberValue)data.values["value-assets"]).value!["Thing"] = "thing-instance";
            data.members["thing-member"].Storage = NeoMemberStorage.Immutable;
            data.classes["thing-class"].allowedStorage = NeoMemberStorage.Immutable;
            data.classes["thing-class"].schema["Other"] = "other-member";
            data.members["other-member"] = new IntMember
            {
                id = "other-member",
                name = "Other",
                kind = MemberKind.Int,
                defaultValue = new NumberMemberValueBase { value = 7 },
            };
            if (selection)
            {
                data.enums["choices"] = new NeoCompose.Runtime.Json.Enum
                {
                    id = "choices",
                    name = "Choices",
                    projectId = "p75-project",
                    options = new Dictionary<string, EnumOption>
                    {
                        ["one"] = new EnumOption { text = "One" },
                        ["two"] = new EnumOption { text = "Two" },
                    },
                };
                data.members["thing-count"] = new EnumMember
                {
                    id = "thing-count",
                    name = "Count",
                    kind = MemberKind.Enum,
                    enumId = "choices",
                    defaultValue = new ArrayMemberValueBase { value = new[] { "one" } },
                };
            }
            if (!selection)
            {
                var observer = SchemaClass("observer-class", "Observer", NeoMemberStorage.Save);
                observer.schema["Copied"] = "copied-member";
                data.classes[observer.id] = observer;
                data.classes["save-root-class"].schema["Observer"] = "observer-member";
                data.members["observer-member"] = new ClassMember
                {
                    id = "observer-member",
                    name = "Observer",
                    kind = MemberKind.Class,
                    DeclaredClassId = observer.id,
                    Storage = NeoMemberStorage.Save,
                };
                data.members["copied-member"] = new IntMember
                {
                    id = "copied-member",
                    name = "Copied",
                    kind = MemberKind.Int,
                    defaultValue = new NumberMemberValueBase
                    {
                        init = new InitializerBody
                        {
                            // Exact-row references follow the effective overlay.
                            // An Assets-root read intentionally stays Asset-scoped.
                            code = "",
                            compiled = new FunctionWithReturnType
                            {
                                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                                parameters = new[]
                                {
                                    ConstructorVariable("__this__", ClassType(observer.id)),
                                    ConstructorVariable("__root__", ClassType("__root__")),
                                },
                                typeInfo = IntTypeInfo(),
                                instructions = new Instruction[]
                                {
                                    new ReturnInstruction
                                    {
                                        type = InstructionKind.Return,
                                        pointer = new ReferencePointer
                                        {
                                            type = PointerKind.Reference, valueId = "authored-count",
                                        },
                                    },
                                },
                            },
                        },
                    },
                };
                var observerValue = ObjectValue("observer-instance", observer.id);
                observerValue.instanceConstructorId = null;
                observerValue.constructorArgs = new Dictionary<string, JToken?>();
                data.values[observerValue.id] = observerValue;
                ((ObjectMemberValue)data.values["value-save"]).value!["Observer"] = observerValue.id;
            }
            // The writable view inherits its destination store while the
            // authored leaf remains Asset-owned until its first overlay.
            data.values["authored-count"] = selection
                ? new ArrayMemberValue { id = "authored-count", value = new[] { "one" } }
                : new NumberMemberValue { id = "authored-count", value = 5 };
            ((ObjectMemberValue)data.values["thing-instance"]).value!["Count"] = "authored-count";
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            var thing = client.assets.Get<NeoMemberClass>("Thing");
            string changedId = thing.Get<NeoMember>("Count").value!.id;
            string otherId = thing.Get<NeoMember>("Other").value!.id;
            Assert.IsTrue(client.TryGetValueOwnership(changedId, out var beforeOwnership));
            Assert.AreEqual(NeoValueOwnership.Asset, beforeOwnership, "The first write must cross the ownership boundary.");
            Assert.IsTrue(client.TryGetValue(otherId, out MemberValue? otherBefore));
            NeoMemberIntWritable? copied = selection ? null : client.save
                .Get<NeoMemberClassWritable>("Observer").Get<NeoMemberIntWritable>("Copied");
            if (copied is not null)
                Assert.AreEqual(5, copied.value!.value);
            int constructions = client.VirtualConstructionCount;
            var writable = thing.AsWritableView(storage);
            if (selection)
                writable.Get<NeoMemberEnumWritable>("Count").Set(new[] { "two" });
            else
                writable.Get<NeoMemberIntWritable>("Count").Set(9);
            Assert.IsTrue(client.TryGetValueOwnership(changedId, out var afterOwnership));
            Assert.AreEqual(storage, afterOwnership);
            Assert.IsTrue(client.TryGetValue(otherId, out MemberValue? otherAfter));
            Assert.AreSame(otherBefore, otherAfter, "A leaf override must reuse the unrelated constructed default.");
            if (copied is not null)
                Assert.AreEqual(5, copied.value!.value, "A captured value stays fixed after the input changes.");
            Assert.AreEqual(constructions, client.VirtualConstructionCount);
            if (selection)
                CollectionAssert.AreEqual(new[] { "two" }, writable.Get<NeoMemberEnumWritable>("Count").value!.value);
            else
                Assert.AreEqual(9, writable.Get<NeoMemberIntWritable>("Count").value!.value);
        }

        [Test]
        public void SparseInstanceTracksDefaultAndWritesAtStableVirtualId()
        {
            using NeoClient first = NeoTestSaveStack.ClientFromSchema(BuildProjectData());
            NeoMemberClassWritable firstThing =
                first.save.Get<NeoMemberClassWritable>("Thing");
            NeoMemberIntWritable firstCount =
                firstThing.Get<NeoMemberIntWritable>("Count");

            Assert.AreEqual(5d, firstCount.value!.value);
            string virtualId = firstCount.value.id;
            Assert.AreEqual("35f55577-5ef0-5bf5-861b-070aa19817f5", virtualId);

            firstCount.Set(9);

            Assert.AreEqual(virtualId, firstCount.value!.id);
            Assert.AreEqual(9d, firstCount.value.value);
            Assert.AreEqual(virtualId, first.saveValues[virtualId].id);
            // The authored root stays sparse: runtime writes shadow the leaf
            // directly and do not materialize a parent spine into the save.
            Assert.AreEqual(1, first.saveValues.Count);

            using NeoClient second = NeoTestSaveStack.ClientFromSchema(BuildProjectData(7));
            NeoMemberIntWritable secondCount = second.save
                .Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberIntWritable>("Count");
            Assert.AreEqual(7d, secondCount.value!.value);
            Assert.AreEqual(virtualId, secondCount.value.id);
        }

        [Test]
        public void SparseImplicitInstanceReplaysItsPlacementMembersAuthoredDefault()
        {
            ProjectData data = BuildProjectData(defaultCount: 1);
            var placement = (ClassMember)data.members["thing-member"];
            placement.defaultValue = new ObjectMemberValueBase
            {
                classId = "thing-class",
                value = new Dictionary<string, string>
                {
                    ["Count"] = "placement-count",
                },
            };
            data.values["placement-count"] = new NumberMemberValue
            {
                id = "placement-count",
                value = 5,
            };

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);

            Assert.AreEqual(
                5d,
                client.save
                    .Get<NeoMemberClassWritable>("Thing")
                    .Get<NeoMemberIntWritable>("Count")
                    .value!.value,
                "An implicit construction pair delegates content to the placement declaration, not bare new C().");
        }

        [Test]
        public void OptionalLiteralDefaultIsMaterializedDuringConstruction()
        {
            ProjectData data = BuildProjectData();
            data.members["thing-count"].Requirement = NeoMemberRequirementKind.Optional;
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            Assert.AreEqual(5d, client.save.Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberIntWritable>("Count").value!.value);
        }

        [Test]
        public void SparseGenericInstanceUsesItsStoredStampForAggregateArguments()
        {
            ProjectData data = BuildGenericConstructorProjectData();

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoMemberClassWritable payload = client.save
                .Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberClassWritable>("Payload");

            Assert.AreEqual(
                "from generic default",
                payload.Get<NeoMemberStringWritable>("Name").value!.value);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void GenericLookupInitializerKeepsTheSelectionWrapperAndCatalogOwnership(bool placementOnly)
        {
            ProjectData data = BuildGenericConstructorProjectData();
            data.classes["payload-class"].allowedStorage = NeoMemberStorage.Immutable;
            data.members["catalog-entry"] = new ClassMember
            {
                id = "catalog-entry",
                projectId = "p75-project",
                name = "CatalogEntry",
                kind = MemberKind.Class,
                DeclaredClassId = "payload-class",
                Requirement = NeoMemberRequirementKind.Required,
                Storage = NeoMemberStorage.Immutable,
            };
            data.members["catalog"] = new ListMember
            {
                id = "catalog",
                projectId = "p75-project",
                name = "Catalog",
                kind = MemberKind.List,
                entryMemberId = "catalog-entry",
                ListKind = NeoListKind.Ordered,
                Requirement = NeoMemberRequirementKind.Required,
                Storage = NeoMemberStorage.Immutable,
                valueId = "catalog-values",
            };
            data.values["catalog-values"] = new ArrayMemberValue
            {
                id = "catalog-values",
                value = new[] { "constructor-payload" },
            };
            data.classes["assets-root-class"].schema["Catalog"] = "catalog";
            ((ObjectMemberValue)data.values["value-assets"]).value!["Catalog"] = "catalog-values";
            // P127 stores the Reference<Payload> type, not a Lookup descriptor member.
            TypeBinding binding = TestTypeBindings.Reference(TestTypeBindings.Class("payload-class"));
            var instance = (ObjectMemberValue)data.values["thing-instance"];
            instance.genericBindings = TestTypeBindings.Stamp(("thing-param-t", binding));
            if (placementOnly)
            {
                ((ClassMember)data.members["thing-member"]).classArguments =
                    TestTypeBindings.Arguments(("thing-param-t", binding));
                instance.genericBindings = null;
            }
            ConstructorRecord constructor = data.constructors["thing-ctor"];
            var argument = new FunctionArgumentTypeInfo
            {
                name = "InitialItem",
                type = MemberKind.Class,
                classId = "payload-class",
                required = true,
            };
            constructor.argumentTypes = new[] { argument };
            constructor.action!.parameters[2].typeInfo = argument;
            ((GenericMember)data.members["thing-payload"]).defaultValue = new NullMemberValueBase
            {
                init = ReturnVariableInitializer("InitialItem", argument,
                    constructor.action.parameters, "__arg_0__"),
            };

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            var root = (ObjectMemberValue)data.values["thing-instance"];
            Assert.IsFalse(root.value!.ContainsKey("Payload"));
            MemberValue? resolved = client.ResolveClassChildRow(root, "Payload");
            Assert.IsInstanceOf<ArrayMemberValue>(resolved);
            CollectionAssert.AreEqual(new[] { "constructor-payload" }, ((ArrayMemberValue)resolved!).value);
            Assert.AreNotEqual("constructor-payload", resolved.id);
            CollectionAssert.AreEqual(new[] { "constructor-payload" }, client.save
                .Get<NeoMemberClassWritable>("Thing").Get<NeoMemberLookup>("Payload").Selected());
            Assert.IsTrue(client.TryGetValueOwnership("constructor-payload", out NeoValueOwnership ownership));
            Assert.AreEqual(NeoValueOwnership.Asset, ownership);
            Assert.IsFalse(client.TryFindOwnedParent(NeoValueOwnership.Save, "constructor-payload", out _));
        }

        [Test]
        public void OmittedNestedClassWaitsForItsComputedDefaultDuringRootReplay()
        {
            ProjectData data = BuildNestedProjectData();
            var type = new PrimitiveTypeInfo { type = MemberKind.Int, required = true };
            ((IntMember)data.members["deep-count"]).defaultValue = new NumberMemberValueBase
            {
                init = new InitializerBody
                {
                    code = "5",
                    compiled = new FunctionWithReturnType
                    {
                        compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                        parameters = Array.Empty<Variable>(),
                        typeInfo = type,
                        instructions = new Instruction[] { new ReturnInstruction
                        {
                            type = InstructionKind.Return,
                            pointer = new ValuePointer { type = PointerKind.Value,
                                value = new Value { typeInfo = type, value = JToken.FromObject(5) } },
                        } },
                    },
                },
            };
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            Assert.AreEqual(5, client.save.Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberClassWritable>("Nested").Get<NeoMemberClassWritable>("Deep")
                .Get<NeoMemberIntWritable>("Count").value!.value);
        }

        /// <summary>
        /// Issue #261. An unstamped stored row that omits a field with a
        /// computed default gets it the way construction would: the omitted
        /// field's initializer runs in the row's default projection and the
        /// result resolves at a deterministic virtual id.
        /// </summary>
        [Test]
        public void UnstampedSparseRowEvaluatesItsOmittedComputedDefault()
        {
            ProjectData data = BuildProjectData();
            var plainClass = SchemaClass(
                "plain-class",
                "Plain",
                NeoMemberStorage.Save);
            plainClass.schema["Count"] = "plain-count";
            data.classes[plainClass.id] = plainClass;
            data.members["plain-member"] = new ClassMember
            {
                id = "plain-member",
                projectId = "p75-project",
                name = "Plain",
                kind = MemberKind.Class,
                DeclaredClassId = plainClass.id,
                Requirement = NeoMemberRequirementKind.Required,
            };
            data.members["plain-count"] = new IntMember
            {
                id = "plain-count",
                projectId = "p75-project",
                name = "Count",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = ComputedIntInitializer(5),
            };
            data.classes["save-root-class"].schema["Plain"] = "plain-member";
            data.values["plain-value"] = ObjectValue("plain-value", plainClass.id);
            ((ObjectMemberValue)data.values["value-save"]).value!["Plain"] = "plain-value";

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);

            NeoMemberIntWritable count = client.save.Get<NeoMemberClassWritable>("Plain")
                .Get<NeoMemberIntWritable>("Count");
            Assert.AreEqual(5, count.value!.value);
            Assert.IsTrue(client.TryGetVirtualClassChildValueId("plain-value", "Count", out string? virtualId));
            Assert.AreEqual(virtualId, count.value.id);
            Assert.IsFalse(((ObjectMemberValue)data.values["plain-value"]).value!.ContainsKey("Count"),
                "the stored row stays sparse");
        }

        /// <summary>
        /// Issue #261. A row without a recipe has no constructor arguments, so
        /// an omitted field whose initializer reads one cannot be supplied.
        /// The load reports that row and continues; the row's stored fields
        /// still read.
        /// </summary>
        [Test]
        public void UnstampedSparseRowReportsAnOmittedConstructorArgumentInitializer()
        {
            ProjectData data = BuildProjectData();
            var plainClass = SchemaClass(
                "plain-class",
                "Plain",
                NeoMemberStorage.Save);
            plainClass.schema["Count"] = "plain-count";
            plainClass.schema["Seed"] = "plain-seed";
            plainClass.constructorIds = new[] { "plain-ctor" };
            data.classes[plainClass.id] = plainClass;
            var seedArgument = new FunctionArgumentTypeInfo
            {
                name = "Seed",
                type = MemberKind.Int,
                required = true,
            };
            data.constructors["plain-ctor"] = new ConstructorRecord
            {
                id = "plain-ctor",
                projectId = "p75-project",
                classId = plainClass.id,
                argumentTypes = new[] { seedArgument },
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[] { ConstructorVariable("__this__", ClassType(plainClass.id)), ConstructorVariable("__root__", ClassType("save-root-class")), ConstructorVariable("__arg_0__", seedArgument) },
                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                    instructions = Array.Empty<Instruction>(),
                },
            };
            data.members["plain-member"] = new ClassMember
            {
                id = "plain-member",
                projectId = "p75-project",
                name = "Plain",
                kind = MemberKind.Class,
                DeclaredClassId = plainClass.id,
                Requirement = NeoMemberRequirementKind.Required,
            };
            data.members["plain-count"] = new IntMember
            {
                id = "plain-count",
                projectId = "p75-project",
                name = "Count",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = ComputedIntInitializer(5),
            };
            data.members["plain-seed"] = new IntMember
            {
                id = "plain-seed",
                projectId = "p75-project",
                name = "Seed",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new NumberMemberValueBase
                {
                    init = new InitializerBody
                    {
                        code = "Seed",
                        compiled = new FunctionWithReturnType
                        {
                            compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                            parameters = new[] { ConstructorVariable("__this__", ClassType(plainClass.id)), ConstructorVariable("__root__", ClassType("save-root-class")), ConstructorVariable("__arg_0__", seedArgument) },
                            typeInfo = IntTypeInfo(),
                            instructions = new Instruction[]
                            {
                                new ReturnInstruction
                                {
                                    type = InstructionKind.Return,
                                    pointer = new VariablePointer { type = PointerKind.Variable, variableId = "__arg_0__" },
                                },
                            },
                        },
                    },
                },
            };
            data.classes["save-root-class"].schema["Plain"] = "plain-member";
            data.values["plain-count-value"] = new NumberMemberValue { id = "plain-count-value", value = 7 };
            data.values["plain-value"] = ObjectValue("plain-value", plainClass.id);
            ((ObjectMemberValue)data.values["plain-value"]).value!["Count"] = "plain-count-value";
            ((ObjectMemberValue)data.values["value-save"]).value!["Plain"] = "plain-value";

            UnityEngine.TestTools.LogAssert.Expect(
                UnityEngine.LogType.Error,
                new System.Text.RegularExpressions.Regex(
                    "Stored row 'plain-value' of class 'plain-class'.*Initializer 'Seed' cannot resolve its declaring constructor scope"));
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);

            NeoMemberClassWritable plain = client.save.Get<NeoMemberClassWritable>("Plain");
            Assert.AreEqual(7, plain.Get<NeoMemberIntWritable>("Count").value!.value);
            Assert.IsFalse(plain.TryGet("Seed", out NeoMemberIntWritable? _));
        }

        [Test]
        public void ParentIndexInfersOnlyConflictingArraysAndKeepsLookupNonOwnership()
        {
            ProjectData data = BuildProjectData();
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            const int arrayCount = 2048;
            for (int index = 0; index < arrayCount; index++)
            {
                string id = $"unplaced-array-{index}";
                data.values[id] = new ArrayMemberValue
                {
                    id = id,
                    value = new[] { $"unplaced-child-{index}" },
                };
            }

            var flags = System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.NonPublic;
            var build = typeof(NeoClient).GetMethod(
                "BuildParentByValueId",
                flags)!;
            var stopwatch = Stopwatch.StartNew();
            var parents = (Dictionary<string, string>)build.Invoke(
                client,
                new object[] { data.values.Values.ToArray() })!;
            stopwatch.Stop();

            Assert.AreEqual(
                arrayCount,
                parents.Count(pair => pair.Key.StartsWith(
                    "unplaced-child-",
                    StringComparison.Ordinal)));
            TestContext.WriteLine(
                $"Indexed {arrayCount} uncontested arrays in {stopwatch.Elapsed.TotalMilliseconds:F3} ms.");

            data.members["proof-entry"] = new StringMember
            {
                id = "proof-entry",
                projectId = "p75-project",
                name = "ProofEntry",
                kind = MemberKind.String,
                Requirement = NeoMemberRequirementKind.Required,
            };

            void AddList(string memberId, string valueId)
            {
                data.members[memberId] = new ListMember
                {
                    id = memberId,
                    projectId = "p75-project",
                    name = memberId,
                    kind = MemberKind.List,
                    valueId = valueId,
                    entryMemberId = "proof-entry",
                    ListKind = NeoListKind.Ordered,
                    Requirement = NeoMemberRequirementKind.Required,
                };
            }
            void AddLookup(string memberId, string valueId, string listMemberId)
            {
                data.members[memberId] = new LookupMember
                {
                    id = memberId,
                    projectId = "p75-project",
                    name = memberId,
                    kind = MemberKind.Lookup,
                    valueId = valueId,
                    collectionMemberId = listMemberId,
                    Selection = NeoMemberSelectionKind.Multi,
                    Requirement = NeoMemberRequirementKind.Required,
                };
            }
            void AddArray(string valueId, string childId) =>
                data.values[valueId] = new ArrayMemberValue
                {
                    id = valueId,
                    value = new[] { childId },
                };

            AddList("list-after", "list-after-values");
            AddLookup("lookup-before", "lookup-before-values", "list-after");
            AddArray("lookup-before-values", "lookup-first-child");
            AddArray("list-after-values", "lookup-first-child");
            AddList("list-before", "list-before-values");
            AddLookup("lookup-after", "lookup-after-values", "list-before");
            AddArray("list-before-values", "list-first-child");
            AddArray("lookup-after-values", "list-first-child");
            client.InvalidateSchemaResolutionCaches();

            stopwatch.Restart();
            parents = (Dictionary<string, string>)build.Invoke(
                client,
                new object[] { data.values.Values.ToArray() })!;
            stopwatch.Stop();
            Assert.AreEqual("list-after-values", parents["lookup-first-child"]);
            Assert.AreEqual("list-before-values", parents["list-first-child"]);
            TestContext.WriteLine(
                $"Indexed {arrayCount} arrays plus both Lookup/List orderings in {stopwatch.Elapsed.TotalMilliseconds:F3} ms.");
        }

        [TestCase(42d, false)]
        [TestCase(null, false)]
        [TestCase(42d, true)]
        [TestCase(null, true)]
        public void SparseComputedLeafWaitsForConstructorReplay(double? expected, bool immutable)
        {
            ProjectData data = BuildProjectData();
            var argument = new FunctionArgumentTypeInfo
            {
                name = "InitialCount",
                type = MemberKind.Int,
                required = expected.HasValue,
            };
            var parameters = new[]
            {
                ConstructorVariable("__this__", ClassType("thing-class")),
                ConstructorVariable("__root__", ClassType("save-root-class")),
                ConstructorVariable("__arg_0__", argument),
            };
            data.classes["thing-class"].constructorIds = new[] { "thing-ctor" };
            data.constructors["thing-ctor"] = new ConstructorRecord
            {
                id = "thing-ctor",
                projectId = "p75-project",
                classId = "thing-class",
                argumentTypes = new[] { argument },
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = parameters,
                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                    instructions = Array.Empty<Instruction>(),
                },
            };
            data.members["thing-count"].Requirement = expected.HasValue
                ? NeoMemberRequirementKind.Required : NeoMemberRequirementKind.Optional;
            ((IntMember)data.members["thing-count"]).defaultValue = new NumberMemberValueBase
            {
                init = ReturnVariableInitializer("InitialCount", argument, parameters, "__arg_0__"),
            };
            var root = (ObjectMemberValue)data.values["thing-instance"];
            root.instanceConstructorId = "thing-ctor";
            root.constructorArgs = new Dictionary<string, JToken?> { ["__arg_0__"] = expected.HasValue ? JToken.FromObject(expected.Value) : JValue.CreateNull() };

            if (immutable)
                data.members["thing-count"].Storage = NeoMemberStorage.Immutable;
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);

            var count = client.save.Get<NeoMemberClassWritable>("Thing").Get<NeoMemberInt>("Count");
            Assert.AreEqual(expected, count.value!.value);
            if (immutable)
                Assert.IsNotInstanceOf<NeoMemberIntWritable>(count);
        }

        [Test]
        public void NullReferencePayloadDoesNotBecomeAContainmentEdge()
        {
            ProjectData data = BuildProjectData();
            data.values["member-reference"] = new ObjectMemberValue
            {
                id = "member-reference",
                value = new Dictionary<string, string>
                {
                    ["memberId"] = "thing-count",
                    ["valueId"] = null!,
                },
            };

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);

            Assert.AreEqual(5d, client.save.Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberIntWritable>("Count").value!.value);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void GenericInitializerRetainsItsPlacementWhenConstructedAndImported(bool computed)
        {
            ProjectData data = BuildGenericConstructorProjectData();
            var literalDefault = ((GenericMember)data.members["thing-payload"]).defaultValue;
            const string parameterId = "payload-param";
            data.classes["payload-class"].genericParams = new List<GenericParamDeclaration>
            {
                new() { id = parameterId, name = "T" },
            };
            data.members["payload-name"] = new GenericMember
            {
                id = "payload-name",
                name = "Name",
                kind = MemberKind.Generic,
                genericParamId = parameterId,
            };
            ((ObjectMemberValue)data.values["constructor-payload"]).genericBindings =
                TestTypeBindings.Stamp((parameterId, TestTypeBindings.Of(MemberKind.String)));
            ((ObjectMemberValue)data.values["thing-instance"]).genericBindings = TestTypeBindings.Stamp((
                "thing-param-t",
                TestTypeBindings.Class("payload-class", true, (parameterId, TestTypeBindings.Of(MemberKind.String)))));
            var stringType = new PrimitiveTypeInfo { type = MemberKind.String, required = true };
            var payloadType = ClassType("payload-class");
            payloadType.typeArguments = new Dictionary<string, TypeInfo> { [parameterId] = stringType };
            ((GenericMember)data.members["thing-payload"]).defaultValue = new NullMemberValueBase
            {
                init = new InitializerBody
                {
                    code = "new Payload<string>() { Name = \"initialized\" }",
                    compiled = new FunctionWithReturnType
                    {
                        compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                        parameters = Array.Empty<Variable>(),
                        typeInfo = payloadType,
                        instructions = new Instruction[]
                        {
                            new ReturnInstruction
                            {
                                type = InstructionKind.Return,
                                pointer = new FunctionPointer
                                {
                                    type = PointerKind.Function,
                                    function = new DeclaredConstructorFunction
                                    {
                                        type = FunctionKind.DeclaredConstructor,
                                        info = new DeclaredConstructorInfo
                                        {
                                            schemaClassInfo = payloadType,
                                            constructorId = null,
                                            args = Array.Empty<DeclaredConstructorArgument>(),
                                            fields = new[]
                                            {
                                                new FunctionClassConstructorField
                                                {
                                                    schemaKey = "Name", memberId = "payload-name",
                                                    valuePointer = new ValuePointer
                                                    {
                                                        type = PointerKind.Value,
                                                        value = new Value { typeInfo = stringType, value = "initialized" },
                                                    },
                                                },
                                            },
                                        },
                                    },
                                },
                            },
                        },
                    },
                },
            };

            if (!computed)
                ((GenericMember)data.members["thing-payload"]).defaultValue = literalDefault;

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);

            Assert.AreEqual(computed ? "initialized" : "from generic default", client.save.Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberClassWritable>("Payload").Get<NeoMemberStringWritable>("Name").value!.value);
            var payload = client.save.Get<NeoMemberClassWritable>("Thing").Get<NeoMemberClassWritable>("Payload");
            using var projected = NeoGeneratedTypesSupport.ReadRequiredNSPropertyClass<NeoMemberClass>(
                client, NSGetterEvaluator.UnwrapRow(payload.value!, new NSGetterEvaluator.Context(client, null, null), NeoValueOwnership.Save), true, (_, node) => node, (_, node) => node);
            Assert.AreEqual(computed ? "initialized" : "from generic default",
                projected.Get<NeoMemberStringWritable>("Name").value!.value);
            // Runtime construction also checks completeness, unlike sparse replay.
            var fields = new[] { new NeoGeneratedTypesSupport.RuntimeConstructorField
                { schemaKey = "Name", memberId = "payload-name", value = "runtime" } };
            var resolved = NeoGeneratedTypesSupport.ResolveDeclaredConstructor(client, payloadType,
                null, Array.Empty<string>(), fields, TestTypeBindings.Arguments((parameterId, TestTypeBindings.Of(MemberKind.String))));
            var constructed = NeoGeneratedTypesSupport.ConstructDeclaredClassValue(resolved,
                resolved.NewArgumentValues(), fields, new NSGetterEvaluator.Context(client, null, null));
            Assert.AreEqual("runtime", constructed.Get<NeoMemberStringWritable>("Name").value!.value);

        }

        [Test]
        public void AuthoredImmutableInstanceReplaysWithoutAllowingRuntimeConstruction()
        {
            ProjectData data = BuildProjectData();
            data.classes["thing-class"].allowedStorage = NeoMemberStorage.Immutable;
            data.classes["save-root-class"].schema.Remove("Thing");
            data.classes["assets-root-class"].schema["Thing"] = "thing-member";
            data.members["thing-member"].Storage = NeoMemberStorage.Immutable;
            ((ObjectMemberValue)data.values["value-save"]).value!.Remove("Thing");
            ((ObjectMemberValue)data.values["value-assets"]).value!["Thing"] = "thing-instance";

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);

            Assert.AreEqual(5d, client.assets.Get<NeoMemberClass>("Thing")
                .Get<NeoMemberInt>("Count").value!.value);
            Assert.Throws<InvalidOperationException>(() =>
                NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(client, "thing-class", null,
                    Array.Empty<NeoDeclaredConstructorArgument>(), Array.Empty<NeoGeneratedConstructorValue>()));
        }

        [Test]
        public void SaveScopedReadFallsThroughToAnAssetOwnedVirtualRow()
        {
            // Assets underlie every graph, so a Save- or Session-scoped read
            // that misses its own store falls through to them. A virtual row
            // has to fall through exactly like the authored row it stands in
            // for — an NSProperty getter invoked with Save ownership over an
            // asset-owned instance reads its receiver through this path.
            ProjectData data = BuildProjectData();
            data.classes["thing-class"].allowedStorage = NeoMemberStorage.Immutable;
            data.classes["save-root-class"].schema.Remove("Thing");
            data.classes["assets-root-class"].schema["Thing"] = "thing-member";
            data.members["thing-member"].Storage = NeoMemberStorage.Immutable;
            ((ObjectMemberValue)data.values["value-save"]).value!.Remove("Thing");
            ((ObjectMemberValue)data.values["value-assets"]).value!["Thing"] = "thing-instance";

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            string virtualId = client.assets.Get<NeoMemberClass>("Thing")
                .Get<NeoMemberInt>("Count").value!.id;
            Assert.IsFalse(client.values.ContainsKey(virtualId),
                "The leaf has to be virtual for this to test anything.");

            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Asset, virtualId, out MemberValue? asAsset));
            Assert.AreEqual(virtualId, asAsset!.id);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Save, virtualId, out MemberValue? asSave));
            Assert.AreEqual(virtualId, asSave!.id);
            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Session, virtualId, out MemberValue? asSession));
            Assert.AreEqual(virtualId, asSession!.id);
        }

        [Test]
        public void AssetScopedReadStillRefusesASaveOwnedVirtualRow()
        {
            // The reverse never falls through: assets must not resolve through
            // a writable graph the caller asked to stay out of.
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(BuildProjectData());
            string virtualId = client.save.Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberIntWritable>("Count").value!.id;
            Assert.IsFalse(client.values.ContainsKey(virtualId));

            Assert.IsTrue(client.TryGetValue(
                NeoValueOwnership.Save, virtualId, out MemberValue? asSave));
            Assert.AreEqual(virtualId, asSave!.id);
            Assert.IsFalse(client.TryGetValue(
                NeoValueOwnership.Asset, virtualId, out MemberValue? _));
        }

        [Test]
        public void VariantReferenceClonePreservesLookupIdentityWithoutAliasing()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(BuildProjectData());
            var source = new VariantMemberValue
            {
                id = "variant-ref",
                value = new VariantRefValue { classId = "target", variantId = "variant", rowValueId = "row" },
            };

            var clone = (VariantMemberValue)client.CloneRowForWrite(source);

            Assert.AreEqual("target", clone.value!.classId);
            Assert.AreEqual("variant", clone.value.variantId);
            Assert.AreEqual("row", clone.value.rowValueId);
            clone.value.rowValueId = "changed";
            Assert.AreEqual("row", source.value.rowValueId);
        }

        [Test]
        public void NullOptionalClassDoesNotMaterializeItsComputedChildren()
        {
            ProjectData data = BuildProjectData();
            var placement = (ClassMember)data.members["thing-member"];
            placement.Requirement = NeoMemberRequirementKind.Optional;
            placement.defaultValue = new ObjectMemberValueBase { value = null };
            ((ObjectMemberValue)data.values["value-save"]).value!.Remove("Thing");
            data.values.Remove("thing-instance");
            ((IntMember)data.members["thing-count"]).defaultValue = new NumberMemberValueBase
            {
                init = ReturnVariableInitializer("InitialCount",
                    new PrimitiveTypeInfo { type = MemberKind.Int, required = true },
                    Array.Empty<Variable>(), "__arg_0__"),
            };

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);

            NeoMemberClassWritable thing = client.save.Get<NeoMemberClassWritable>("Thing");
            Assert.IsNull(thing.value!.value);
            Assert.IsFalse(thing.TryGet<NeoMemberIntWritable>("Count", out _));
        }

        [Test]
        public void ReplayTakesAbstractSlotFromTheStoredConcreteChild()
        {
            ProjectData data = BuildNestedProjectData();
            data.classes["nested-class"].Modifier = NeoClassModifierKind.Abstract;
            ((ClassMember)data.members["thing-nested"]).defaultValue = null;
            NeoSchemaClass concrete = SchemaClass("concrete-class", "Concrete", NeoMemberStorage.Save);
            concrete.extendsClassId = "nested-class";
            data.classes[concrete.id] = concrete;
            data.values["concrete-child"] = ObjectValue("concrete-child", concrete.id);
            ((ObjectMemberValue)data.values["thing-instance"]).value!["Nested"] = "concrete-child";

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);

            NeoMemberClassWritable child = client.save.Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberClassWritable>("Nested");
            Assert.AreEqual("concrete-class", child.value!.classId);
            Assert.AreEqual(5d, child.Get<NeoMemberClassWritable>("Deep")
                .Get<NeoMemberIntWritable>("Count").value!.value);
        }

        [Test]
        public void SparseSpineRowsAtVirtualIdsPreserveDeeperOverrides()
        {
            string nestedId;
            string deepId;
            string countId;
            using (NeoClient probe = NeoTestSaveStack.ClientFromSchema(
                BuildNestedProjectData()))
            {
                NeoMemberClassWritable nested = probe.save
                    .Get<NeoMemberClassWritable>("Thing")
                    .Get<NeoMemberClassWritable>("Nested");
                NeoMemberClassWritable deep = nested
                    .Get<NeoMemberClassWritable>("Deep");
                nestedId = nested.value!.id;
                deepId = deep.value!.id;
                countId = deep.Get<NeoMemberIntWritable>("Count").value!.id;
            }

            ProjectData data = BuildNestedProjectData();
            // Web sparse writes keep Class spine rows at their virtual ids,
            // without reattaching them to each ancestor body.
            data.values[nestedId] = ObjectValue(nestedId, "nested-class");
            data.values[deepId] = ObjectValue(deepId, "deep-class");
            data.values[countId] = new NumberMemberValue
            {
                id = countId,
                value = 91,
            };

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoMemberClassWritable nestedValue = client.save
                .Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberClassWritable>("Nested");
            NeoMemberClassWritable deepValue = nestedValue
                .Get<NeoMemberClassWritable>("Deep");

            Assert.AreEqual(nestedId, nestedValue.value!.id);
            Assert.AreEqual(deepId, deepValue.value!.id);
            Assert.AreEqual(
                91d,
                deepValue.Get<NeoMemberIntWritable>("Count").value!.value);
        }

        [Test]
        public void InterfaceRowNamingAnotherClassAtItsVirtualIdReadsThatClass()
        {
            string rewardId;
            using (NeoClient probe = NeoTestSaveStack.ClientFromSchema(
                BuildInterfaceRewardProjectData()))
            {
                rewardId = probe.save
                    .Get<NeoMemberClassWritable>("Thing")
                    .Get<NeoMemberClassWritable>("Reward")
                    .value!.id;
            }

            ProjectData data = BuildInterfaceRewardProjectData();
            // The CLI keeps an authored row's id when it names another class,
            // and stores a fresh construction of that class there (P113 §4.2).
            var gem = ObjectValue(rewardId, "gem-class");
            gem.constructorArgs = new Dictionary<string, JToken?>();
            gem.instanceConstructorId = null;
            data.values[rewardId] = gem;
            ((ObjectMemberValue)data.values["thing-instance"]).value!["Reward"] = rewardId;

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoMemberClassWritable reward = client.save
                .Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberClassWritable>("Reward");

            Assert.AreEqual("gem-class", reward.value!.classId);
            Assert.AreEqual(50d, reward.Get<NeoMemberIntWritable>("Amount").value!.value);
            Assert.AreEqual(3d, reward.Get<NeoMemberIntWritable>("Carats").value!.value);
        }

        [Test]
        public void GenericSlotBoundToAnInterfaceReadsItsRowFields()
        {
            ProjectData data = BuildInterfaceRewardProjectData();
            NeoSchemaClass thingClass = data.classes["thing-class"];
            thingClass.schema.Remove("Reward");
            thingClass.schema["Boxed"] = "thing-boxed";
            data.members.Remove("thing-reward");
            NeoSchemaClass boxClass = SchemaClass("box-class", "Box", NeoMemberStorage.Save);
            boxClass.genericParams = new List<GenericParamDeclaration> { new() { id = "box-t", name = "T" } };
            boxClass.schema["Value"] = "box-value";
            data.classes[boxClass.id] = boxClass;
            data.members["box-value"] = new GenericMember
            {
                id = "box-value",
                projectId = "p75-project",
                name = "Value",
                kind = MemberKind.Generic,
                genericParamId = "box-t",
            };
            data.members["thing-boxed"] = new ClassMember
            {
                id = "thing-boxed",
                projectId = "p75-project",
                name = "Boxed",
                kind = MemberKind.Class,
                DeclaredClassId = boxClass.id,
                Requirement = NeoMemberRequirementKind.Required,
                classArguments = new Dictionary<string, TypeBinding>
                {
                    ["box-t"] = TestTypeBindings.Interface("reward-interface"),
                },
                defaultValue = new ObjectMemberValueBase
                {
                    classId = boxClass.id,
                    value = new Dictionary<string, string> { ["Value"] = "boxed-coin" },
                },
            };
            data.values["boxed-coin"] = ObjectValue("boxed-coin", "coin-class");

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoMemberClassWritable value = client.save
                .Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberClassWritable>("Boxed")
                .Get<NeoMemberClassWritable>("Value");

            Assert.AreEqual("coin-class", value.value!.classId);
            Assert.AreEqual(5d, value.Get<NeoMemberIntWritable>("Amount").value!.value);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void GenericRowInAGenericSlotReadsItsBindingsArguments(bool interfaceBinding)
        {
            ProjectData data = BuildProjectData();
            NeoSchemaClass thingClass = data.classes["thing-class"];
            thingClass.schema.Remove("Count");
            thingClass.schema["Boxed"] = "thing-boxed";
            data.members.Remove("thing-count");
            data.interfaces = new Dictionary<string, Interface>
            {
                ["container"] = new()
                {
                    id = "container",
                    projectId = "p75-project",
                    name = "IContainer",
                    members = new Dictionary<string, InterfaceMember>(),
                    genericParams = new List<GenericParamDeclaration> { new() { id = "container-t", name = "T" } },
                },
            };
            NeoSchemaClass boxClass = SchemaClass("box-class", "Box", NeoMemberStorage.Save);
            boxClass.genericParams = new List<GenericParamDeclaration> { new() { id = "box-t", name = "T" } };
            boxClass.schema["Value"] = "box-value";
            data.classes[boxClass.id] = boxClass;
            NeoSchemaClass crateClass = SchemaClass("crate-class", "Crate", NeoMemberStorage.Save);
            crateClass.genericParams = new List<GenericParamDeclaration> { new() { id = "crate-t", name = "T" } };
            crateClass.schema["Contents"] = "crate-contents";
            crateClass.implementsInterfaces = new List<InterfaceConstruction>
            {
                new()
                {
                    interfaceId = "container",
                    arguments = new Dictionary<string, TypeBinding>
                    {
                        ["container-t"] = TestTypeBindings.Open("crate-class", "crate-t"),
                    },
                },
            };
            data.classes[crateClass.id] = crateClass;
            NeoSchemaClass seedClass = SchemaClass("seed-class", "Seed", NeoMemberStorage.Save);
            seedClass.schema["Label"] = "seed-label";
            data.classes[seedClass.id] = seedClass;

            data.members["box-value"] = new GenericMember
            {
                id = "box-value",
                projectId = "p75-project",
                name = "Value",
                kind = MemberKind.Generic,
                genericParamId = "box-t",
            };
            data.members["crate-contents"] = new ListMember
            {
                id = "crate-contents",
                projectId = "p75-project",
                name = "Contents",
                kind = MemberKind.List,
                entryMemberId = "crate-item",
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new ArrayMemberValueBase { value = Array.Empty<string>() },
            };
            data.members["crate-item"] = new GenericMember
            {
                id = "crate-item",
                projectId = "p75-project",
                name = "Item",
                kind = MemberKind.Generic,
                genericParamId = "crate-t",
            };
            data.members["seed-label"] = new StringMember
            {
                id = "seed-label",
                projectId = "p75-project",
                name = "Label",
                kind = MemberKind.String,
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new StringMemberValueBase { value = "unnamed" },
            };
            (string, TypeBinding) seedArgument = ("crate-t", TestTypeBindings.Class(seedClass.id));
            TypeBinding boxArgument = interfaceBinding
                ? TestTypeBindings.Interface("container", true, ("container-t", seedArgument.Item2))
                : TestTypeBindings.Class(crateClass.id, true, seedArgument);
            data.members["thing-boxed"] = new ClassMember
            {
                id = "thing-boxed",
                projectId = "p75-project",
                name = "Boxed",
                kind = MemberKind.Class,
                DeclaredClassId = boxClass.id,
                Requirement = NeoMemberRequirementKind.Required,
                classArguments = new Dictionary<string, TypeBinding>
                {
                    ["box-t"] = boxArgument,
                },
                defaultValue = new ObjectMemberValueBase
                {
                    classId = boxClass.id,
                    value = new Dictionary<string, string> { ["Value"] = "boxed-crate" },
                },
            };
            var crate = ObjectValue(
                "boxed-crate",
                crateClass.id,
                new Dictionary<string, string> { ["Contents"] = "boxed-contents" });
            // P127 §12.1: the crate in the type-parameter slot is the binding
            // node; its list reads the crate's T one hop away.
            crate.genericBindings = TestTypeBindings.Stamp(("crate-t", TestTypeBindings.Class(seedClass.id)));
            data.values[crate.id] = crate;
            data.values["boxed-contents"] = new ArrayMemberValue
            {
                id = "boxed-contents",
                value = new[] { "boxed-seed" },
                typeSource = NeoTypeSource.OfType(TestTypeBindings.List(TestTypeBindings.Open(crateClass.id, "crate-t")), crate.id),
            };
            var seed = ObjectValue(
                "boxed-seed",
                seedClass.id,
                new Dictionary<string, string> { ["Label"] = "boxed-seed-label" });
            data.values[seed.id] = seed;
            data.values["boxed-seed-label"] = new StringMemberValue { id = "boxed-seed-label", value = "Seven" };

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoMemberClassWritable value = client.save
                .Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberClassWritable>("Boxed")
                .Get<NeoMemberClassWritable>("Value");
            var contents = value.Get<NeoMemberListWritable>("Contents");
            var entry = (NeoMemberClassWritable)contents[0];

            Assert.AreEqual(crateClass.id, value.value!.classId);
            Assert.AreEqual(1, contents.Count);
            Assert.AreEqual(seedClass.id, entry.value!.classId);
            Assert.AreEqual("Seven", entry.Get<NeoMemberStringWritable>("Label").value!.value);
        }

        [Test]
        public void ReplaysInTestsVerifyTheirPlacementShortcuts()
        {
            Assert.IsTrue(
                NeoClient.VerifiesReplayShortcuts,
                "VerifyReplayShortcutsDuringTests did not run for this namespace.");
        }

        [Test]
        public void PersistedNestedSparseRootAtItsVirtualIdReplaysAfterItsParent()
        {
            string nestedId;
            string deepId;
            string saved;
            using (NeoClient first = NeoTestSaveStack.ClientFromSchema(
                BuildNestedProjectData()))
            {
                NeoMemberClassWritable nested = first.save
                    .Get<NeoMemberClassWritable>("Thing")
                    .Get<NeoMemberClassWritable>("Nested");
                nestedId = nested.value!.id;
                deepId = nested.Get<NeoMemberClassWritable>("Deep").value!.id;
                // Before SDK 0.71.4, ToVariant on a nested receiver stored it
                // at its virtual id as a root of its own. Retiring a layer
                // through the provenance stamp writes that row.
                nested.value.instanceAppliedVariantId = "previous-variant";
                first.StampVirtualInstanceVariant(
                    nested,
                    NeoValueOwnership.Save,
                    variantId: null,
                    rowValueId: null);

                Assert.IsTrue(first.saveValues.ContainsKey(nestedId));
                Assert.IsFalse(first.saveValues.ContainsKey("thing-instance"),
                    "The stamp writes the nested stable id without materializing its sparse parent link.");
                saved = first.SerializeSaveData();
            }

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(
                BuildNestedProjectData(),
                loadedSaveContent: saved);

            NeoMemberClassWritable nestedValue = client.save
                .Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberClassWritable>("Nested");
            Assert.AreEqual(nestedId, nestedValue.value!.id);
            Assert.AreEqual(deepId, nestedValue.Get<NeoMemberClassWritable>("Deep").value!.id);
            Assert.IsTrue(client.TryGetValue<ObjectMemberValue>(deepId, out var restoredDefault));
            Assert.AreEqual(deepId, restoredDefault!.id);
            Assert.IsFalse(client.saveValues.ContainsKey(deepId), "Reconstructed defaults remain virtual.");
            Assert.AreEqual(
                5d,
                nestedValue
                    .Get<NeoMemberClassWritable>("Deep")
                    .Get<NeoMemberIntWritable>("Count")
                    .value!.value);
        }

        /// <summary>
        /// A stored row inside a sparse root that omits a defaulted member
        /// replays as its own root and owns its footprint mapping. A later
        /// replay of the enclosing root must not take that mapping over, or
        /// the next write under the row skips it as the enclosing root's
        /// spine and clears its virtual children. Neowyn's reloaded
        /// <c>WorldTime</c> lost its Session <c>OnMorningStart</c> listeners
        /// on the second day end that way.
        /// </summary>
        [Test]
        public void AStoredNestedRootKeepsItsVirtualChildrenAfterItsEnclosingRootReplays()
        {
            static ProjectData Build()
            {
                ProjectData data = BuildNestedProjectData();
                data.classes["thing-class"].schema["Items"] = "items";
                data.members["items"] = new ListMember
                {
                    id = "items",
                    name = "Items",
                    kind = MemberKind.List,
                    entryMemberId = "entry",
                    defaultValue = new ArrayMemberValueBase { value = new[] { "first", "second" } },
                };
                data.members["entry"] = new StringMember { id = "entry", name = "Entry", kind = MemberKind.String };
                data.values["first"] = new StringMemberValue { id = "first", value = "one" };
                data.values["second"] = new StringMemberValue { id = "second", value = "two" };
                data.classes["deep-class"].schema["Marks"] = "marks";
                data.members["marks"] = new ListMember
                {
                    id = "marks",
                    name = "Marks",
                    kind = MemberKind.List,
                    entryMemberId = "entry",
                    defaultValue = new ArrayMemberValueBase { value = new[] { "first", "second" } },
                };
                data.classes["deep-class"].schema["Extra"] = "deep-extra";
                data.members["deep-extra"] = new IntMember
                {
                    id = "deep-extra",
                    projectId = "p75-project",
                    name = "Extra",
                    kind = MemberKind.Int,
                    Requirement = NeoMemberRequirementKind.Required,
                    Storage = NeoMemberStorage.Session,
                    defaultValue = new NumberMemberValueBase { value = 7 },
                };
                return data;
            }
            static NeoMemberClassWritable Deep(NeoClient client) => client.save
                .Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberClassWritable>("Nested")
                .Get<NeoMemberClassWritable>("Deep");
            string saved;
            using (NeoClient first = NeoTestSaveStack.ClientFromSchema(Build()))
            {
                NeoMemberClassWritable deep = Deep(first);
                deep.Get<NeoMemberIntWritable>("Count").Set(8);
                // Neowyn's save stores the row itself, linking its Save fields.
                var save = JObject.Parse(first.SerializeSaveData());
                save["values"]![deep.value!.id] = JObject.FromObject(ObjectValue(
                    deep.value.id,
                    "deep-class",
                    new Dictionary<string, string> { ["Count"] = deep.Get<NeoMemberIntWritable>("Count").value!.id }));
                saved = save.ToString();
            }

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(Build(), loadedSaveContent: saved);
            string deepId = Deep(client).value!.id;
            Assert.IsTrue(client.saveValues.ContainsKey(deepId), "The save stores Deep without its Session member.");
            Assert.IsTrue(client.TryGetVirtualClassChildValueId(deepId, "Extra", out string? extraId));
            Deep(client).Get<NeoMemberIntWritable>("Extra").Set(3);

            client.save.Get<NeoMemberClassWritable>("Thing").Get<NeoMemberListWritable>("Items").RemoveAt(0);
            Deep(client).Get<NeoMemberListWritable>("Marks").RemoveAt(0);

            Assert.IsTrue(client.TryGetVirtualClassChildValueId(deepId, "Extra", out string? afterId));
            Assert.AreEqual(extraId, afterId);
            Assert.AreEqual(3d, Deep(client).Get<NeoMemberIntWritable>("Extra").value!.value);

            // A variant replay of the enclosing root releases rows, and
            // must not release the override under the stored nested root.
            NeoMemberClassWritable thing = client.save.Get<NeoMemberClassWritable>("Thing");
            thing.value!.instanceAppliedVariantId = "previous-variant";
            Assert.DoesNotThrow(() => NeoGeneratedTypesSupport.ApplyVariant(
                new SparseThingValue(client, thing),
                NeoGeneratedTypesSupport.ResolveBaseVariant<SparseThingValue>(client, "thing-class")));
            Assert.IsTrue(client.sessionValues.ContainsKey(extraId!), "the override row survives");
            Assert.AreEqual(3d, Deep(client).Get<NeoMemberIntWritable>("Extra").value!.value);
            Assert.AreEqual(8d, Deep(client).Get<NeoMemberIntWritable>("Count").value!.value);
        }

        private sealed class SparseThingValue : NeoGeneratedClassValue
        {
            internal SparseThingValue(
                NeoClient client,
                NeoMemberClassWritable node)
                : base(
                    client,
                    node,
                    "thing-class",
                    isReadOnly: false,
                    inheritedStorageOwnership: NeoValueOwnership.Save)
            {
            }

            internal static SparseThingValue CreateWritable(
                NeoClient client,
                NeoMemberClassWritable node)
            {
                return new SparseThingValue(client, node);
            }
        }

        /// <summary>
        /// A write under a constructed list entry stores the entry at its
        /// deterministic id while the list above it stays virtual (P75 §3.3).
        /// The stored row is a spine of the outer expansion, not a separate
        /// root: its omitted members — the entry constructor's init-backed
        /// <c>Label</c> and the call site's <c>Name</c> initializer, which only
        /// the outer constructor's replay carries — still resolve there, live,
        /// after a reload, and through a variant replay of the outer root.
        /// Neowyn's damage variants find their sprite child by that
        /// <c>Name</c>.
        /// </summary>
        [Test]
        public void ReloadedListEntryWithAStoredLeafKeepsItsInitBackedMembersThroughToVariant()
        {
            string entryId;
            string childrenId;
            string saved;
            using (NeoClient first = NeoTestSaveStack.ClientFromSchema(
                BuildConstructedUnorderedChildrenProjectData()))
            {
                NeoMemberClassWritable thing = first.save
                    .Get<NeoMemberClassWritable>("Thing");
                // A variant replay keeps the constructed unordered entry:
                // its only ownership edge is its container stamp.
                ReplayAsVariant(first, thing);
                NeoMemberList children = thing.Get<NeoMemberList>("Children");
                childrenId = children.value!.id;
                var entry = (NeoMemberClassWritable)children.Single();
                entryId = entry.value!.id;
                Assert.AreEqual(
                    "call-site",
                    entry.Get<NeoMemberStringWritable>("Label").value!.value);
                entry.Get<NeoMemberStringWritable>("Tag").Set("tagged");
                Assert.IsTrue(
                    first.saveValues.ContainsKey(entryId),
                    "the first write to an omitted member stores the entry at its stable id");
                Assert.IsFalse(
                    first.saveValues.ContainsKey(childrenId),
                    "the list above the entry stays virtual");
                AssertEntry(thing);
                ReplayAsVariant(first, thing);
                AssertEntry(thing);
                saved = first.SerializeSaveData();
            }

            using NeoClient second = NeoTestSaveStack.ClientFromSchema(
                BuildConstructedUnorderedChildrenProjectData(),
                loadedSaveContent: saved);
            NeoMemberClassWritable reloaded = second.save
                .Get<NeoMemberClassWritable>("Thing");
            AssertEntry(reloaded);
            ReplayAsVariant(second, reloaded);
            AssertEntry(reloaded);

            // Re-selecting the base variant over a stale selection replays
            // the root as a variant candidate, the path ToVariant takes.
            static void ReplayAsVariant(NeoClient client, NeoMemberClassWritable root)
            {
                root.value!.instanceAppliedVariantId = "previous-variant";
                Assert.DoesNotThrow(() => NeoGeneratedTypesSupport.ApplyVariant(
                    new SparseThingValue(client, root),
                    NeoGeneratedTypesSupport.ResolveBaseVariant<SparseThingValue>(
                        client,
                        "thing-class")));
                CollectionAssert.IsEmpty(
                    client.FindUnlinkedSaveValueIds(),
                    "the replay leaves no stored row unreachable");
            }

            void AssertEntry(NeoMemberClassWritable root)
            {
                var entry = (NeoMemberClassWritable)root
                    .Get<NeoMemberList>("Children")
                    .Single();
                Assert.AreEqual(
                    entryId,
                    entry.value!.id,
                    "the stored entry is not re-minted under the root's namespace");
                Assert.AreEqual(
                    "tagged",
                    entry.Get<NeoMemberStringWritable>("Tag").value!.value);
                Assert.AreEqual(
                    "Sprite",
                    entry.Get<NeoMemberStringWritable>("Name").value!.value,
                    "the call-site initializer resolves through the outer root");
                NeoMemberStringWritable label = entry.Get<NeoMemberStringWritable>("Label");
                Assert.IsNotNull(
                    label.value,
                    "the init-backed member resolves through the outer root");
                Assert.AreEqual("call-site", label.value!.value);
            }
        }

        [Test]
        public void VariantWritingChildRetiresItsWrapperWithoutPoisoningRetainedList()
        {
            var data = BuildConstructedUnorderedChildrenProjectData();
            AddThingVariant(data);
            using var client = NeoTestSaveStack.ClientFromSchema(data);
            var thing = client.save.Get<NeoMemberClassWritable>("Thing");
            var retained = thing.Get<NeoMemberList>("Children");
            var before = (NeoMemberClassWritable)retained.Single();
            string id = before.value!.id;
            Assert.That(client.TryGetVariant("thing-variant", out VariantRecord? variant), Is.True);
            client.PrepareVariantApply(thing, scoped =>
            {
                NeoVariantSupport.ApplyToNode(client, variant, scoped, NeoValueOwnership.Save);
                var child = (NeoMemberClassWritable)scoped.Get<NeoMemberList>("Children").Single();
                child.Get<NeoMemberStringWritable>("Tag").Set("during-variant");
            });
            foreach (var list in new[] { retained, thing.Get<NeoMemberList>("Children") })
            {
                var child = (NeoMemberClassWritable)list.Single();
                Assert.That(child.isDisposed, Is.False);
                Assert.That(child.value!.id, Is.EqualTo(id));
                Assert.That(child.Get<NeoMemberStringWritable>("Tag").value!.value, Is.EqualTo("during-variant"));
                Assert.That(child.Get<NeoMemberStringWritable>("Name").value!.value, Is.EqualTo("Sprite"));
            }
        }

        /// <summary>
        /// Applying a variant replays its sparse root twice inside one
        /// candidate: once for the new selection, once after its declarative
        /// halves. The second replay must not read the first one's defaults as
        /// stored rows, or they vanish from the candidate. Neowyn's boulder
        /// lost its default <c>PlacementTiles</c> that way, and the placement
        /// check rejected an unchanged footprint.
        /// </summary>
        [Test]
        public void ApplyingAVariantKeepsTheRootsVirtualDefaultsInItsCandidate()
        {
            ProjectData data = BuildConstructedUnorderedChildrenProjectData();
            AddThingVariant(data);
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoMemberClassWritable thing = client.save.Get<NeoMemberClassWritable>("Thing");
            string rootId = thing.value!.id;
            string childrenId = client.ResolveClassChildRow(thing.value, "Children")!.id;
            Assert.IsFalse(client.saveValues.ContainsKey(childrenId), "Children is a virtual default.");
            Assert.IsTrue(client.TryGetVariant("thing-variant", out VariantRecord? record));

            MemberValue? candidateChildren = null;
            client.PrepareVariantApply(thing, scoped =>
            {
                NeoVariantSupport.ApplyToNode(client, record, scoped, NeoValueOwnership.Save);
                candidateChildren = client.ResolveClassChildRow(
                    (ObjectMemberValue)client.ResolveValueRow(rootId)!, "Children");
            });

            Assert.AreEqual(childrenId, candidateChildren?.id, "The candidate still answers the virtual Children list.");
            Assert.AreEqual("thing-variant", ((ObjectMemberValue)client.ResolveValueRow(rootId)!).instanceAppliedVariantId);
            var entry = (NeoMemberClassWritable)thing.Get<NeoMemberList>("Children").Single();
            Assert.AreEqual("Sprite", entry.Get<NeoMemberStringWritable>("Name").value!.value);
        }

        /// <summary>
        /// A variant's root replays its <c>Overrides</c> template into a
        /// virtual instance, which defines the variant rather than living in
        /// the game, so its effects never run (P97 §2.1). Neowyn's sparse plant
        /// stage templates threw from every cue check on load.
        /// </summary>
        [Test]
        public void AVariantsOverridesTemplateRunsNoEffect()
        {
            ProjectData data = BuildConstructedUnorderedChildrenProjectData();
            AddThingVariant(data);
            // NeoVariant(Thing overrides): the authored variant names a sparse
            // template as its argument, and `Overrides = overrides` replays it.
            var overridesArgument = new FunctionArgumentTypeInfo
            {
                name = "overrides",
                type = MemberKind.Class,
                classId = "thing-class",
                required = true,
            };
            Variable[] variantParameters =
            {
                ConstructorVariable("__this__", ClassType("thing-variant-class")),
                ConstructorVariable("__root__", ClassType("__root__")),
                ConstructorVariable("__arg_0__", overridesArgument),
            };
            var variantConstructor = new ConstructorRecord
            {
                id = "thing-variant-ctor",
                projectId = "p75-project",
                classId = "thing-variant-class",
                argumentTypes = new[] { overridesArgument },
                code = string.Empty,
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = variantParameters,
                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                    instructions = Array.Empty<Instruction>(),
                },
            };
            data.constructors[variantConstructor.id] = variantConstructor;
            data.classes["thing-variant-class"].constructorIds = new[] { variantConstructor.id };
            data.members["thing-variant-overrides"] = new ClassMember
            {
                id = "thing-variant-overrides",
                projectId = "p75-project",
                name = "Overrides",
                kind = MemberKind.Class,
                DeclaredClassId = "thing-class",
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new ObjectMemberValueBase
                {
                    init = ReturnVariableInitializer("overrides", ClassType("thing-class"), variantParameters, "__arg_0__"),
                },
            };
            data.classes["thing-variant-class"].schema["Overrides"] = "thing-variant-overrides";
            data.values["thing-variant-template"] = ObjectValue("thing-variant-template", "thing-class", new Dictionary<string, string>());
            var graph = (ObjectMemberValue)data.values["thing-variant-graph"];
            graph.instanceConstructorId = variantConstructor.id;
            graph.constructorArgs = new Dictionary<string, JToken?>
            {
                [NeoClient.ConstructorParameterId(variantConstructor, 0)] = "thing-variant-template",
            };
            // class Thing, Entry { native void Record(); @effect void Check() { this.Record(); } }
            data.members["thing-record"] = new FunctionMember
            {
                id = "thing-record",
                projectId = "p75-project",
                name = "Record",
                kind = MemberKind.Function,
                returnTypeInfo = new VoidTypeInfo { type = MemberKind.Void, required = true },
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                Dispatch = NeoFunctionDispatchKind.Synchronous,
            };
            foreach (string classId in new[] { "thing-class", "entry-class" })
            {
                var self = new VariablePointer { type = PointerKind.Variable, variableId = "__this__" };
                data.members[$"{classId}-check"] = new NSFunctionMember
                {
                    id = $"{classId}-check",
                    projectId = "p75-project",
                    name = "Check",
                    kind = MemberKind.NSFunction,
                    code = "this.Record();",
                    returnTypeInfo = new VoidTypeInfo { type = MemberKind.Void, required = true },
                    argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                    Dispatch = NeoFunctionDispatchKind.Synchronous,
                    Effect = NeoEffectKind.Auto,
                    action = new FunctionWithReturnType
                    {
                        compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                        parameters = new[]
                        {
                            ConstructorVariable("__this__", ClassType(classId)),
                            ConstructorVariable("__root__", ClassType("__root__")),
                        },
                        typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                        instructions = new Instruction[]
                        {
                            new FunctionCallInstruction
                            {
                                type = InstructionKind.FunctionCall,
                                call = new CallFunctionPointer
                                {
                                    type = PointerKind.CallFunction,
                                    memberId = "thing-record",
                                    receiver = CallReceiver.Instance(self),
                                    args = Array.Empty<Pointer>(),
                                    callSiteId = $"{classId}-record",
                                },
                            },
                        },
                    },
                };
                data.classes[classId].schema["Record"] = "thing-record";
                data.classes[classId].schema["Check"] = $"{classId}-check";
            }
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            var ran = new List<string>();
            client.RegisterNativeFunctionInvokers(new Dictionary<string, NeoClient.NeoNativeFunctionInvoker>
            {
                ["thing-record"] = (_, receiver, _, _) =>
                {
                    ran.Add(NeoGeneratedTypesSupport.ValueId(receiver)!);
                    return null;
                },
            });

            client.StartScriptRuntime();

            NeoMemberClassWritable thing = client.save.Get<NeoMemberClassWritable>("Thing");
            var live = thing.Get<NeoMemberList>("Children")
                .Select(entry => ((NeoMemberClassWritable)entry).value!.id)
                .Prepend(thing.value!.id)
                .ToList();
            Assert.Greater(live.Count, 1, "The live Thing constructs entries.");
            CollectionAssert.AreEquivalent(live, ran, "Only the live Thing and its entries run; the variant's template and its entries do not.");
        }

        /// <summary>
        /// The overrides stored under a root — a materialized spine and the
        /// leaf that stored it — live at ids minted from that root's
        /// namespace, so they die with the root, whether an authored root is
        /// tombstoned or a save-owned one is dropped. Neowyn despawns a
        /// destroyed boulder whose sprite child an earlier hit stored; the
        /// orphaned spine's live node then refreshed against the expansion
        /// the removal had just retired.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public void RemovingARootRemovesTheOverridesStoredUnderIt(bool authored)
        {
            const string thingId = "thing-instance";
            ProjectData data = BuildConstructedUnorderedChildrenProjectData();
            var root = (ObjectMemberValue)data.values[thingId];
            string saved;
            using (NeoClient first = NeoTestSaveStack.ClientFromSchema(
                BuildConstructedUnorderedChildrenProjectData()))
            {
                var entry = (NeoMemberClassWritable)first.save
                    .Get<NeoMemberClassWritable>("Thing")
                    .Get<NeoMemberList>("Children")
                    .Single();
                entry.Get<NeoMemberStringWritable>("Tag").Set("tagged");
                saved = first.SerializeSaveData();
            }
            if (!authored)
            {
                var save = JObject.Parse(saved);
                ((JObject)save["values"]!)[thingId] = JObject.FromObject(root);
                saved = save.ToString();
                data.values.Remove(thingId);
            }

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(
                data,
                loadedSaveContent: saved);
            var live = (NeoMemberClassWritable)client.save
                .Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberList>("Children")
                .Single();
            string spineId = live.value!.id;
            string tagId = live.Get<NeoMemberStringWritable>("Tag").value!.id;
            Assert.IsTrue(client.saveValues.ContainsKey(spineId));
            Assert.IsTrue(client.saveValues.ContainsKey(tagId));

            Assert.DoesNotThrow(() =>
            {
                if (authored)
                {
                    client.WriteRemovalTombstone(NeoValueOwnership.Save, thingId);
                    return;
                }
                var plan = new NeoWritePlan(client);
                client.StageOwnedRemoval(plan, NeoValueOwnership.Save, thingId, data.members["thing-member"]);
                plan.Commit();
            });
            Assert.IsFalse(client.saveValues.ContainsKey(spineId), "the spine dies with its root");
            Assert.IsFalse(client.saveValues.ContainsKey(tagId), "so does the leaf under it");
        }

        /// <summary>
        /// Removing a root drops the overrides stored in its namespace in the
        /// removal's own store, never in a lower one: a Session tombstone
        /// over the root keeps the Save overrides for when it lifts.
        /// </summary>
        [Test]
        public void ASessionTombstoneOverARootKeepsItsSaveOverrides()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(
                BuildConstructedUnorderedChildrenProjectData());
            var entry = (NeoMemberClassWritable)client.save
                .Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberList>("Children")
                .Single();
            entry.Get<NeoMemberStringWritable>("Tag").Set("tagged");
            string spineId = entry.value!.id;
            string tagId = entry.Get<NeoMemberStringWritable>("Tag").value!.id;

            Assert.DoesNotThrow(() => client.WriteRemovalTombstone(
                NeoValueOwnership.Session,
                "thing-instance"));

            Assert.IsTrue(client.saveValues.ContainsKey(spineId), "the Save spine outlives a Session removal");
            Assert.IsTrue(client.saveValues.ContainsKey(tagId), "so does the Save leaf under it");
        }

        /// <summary>
        /// P75 §6: a stored entry is a spine of its root, and its construction
        /// is that root's. A variant applied to it writes its layers in place,
        /// so the call-site initializer survives, live and after a reload. It
        /// records no layer, so Base has nothing to retire.
        /// </summary>
        [Test]
        public void AVariantAppliedToAStoredEntryKeepsItTheSpinesOwn()
        {
            string saved;
            string entryId;
            using (NeoClient first = NeoTestSaveStack.ClientFromSchema(
                BuildConstructedUnorderedChildrenProjectData()))
            {
                NeoMemberClassWritable thing = first.save.Get<NeoMemberClassWritable>("Thing");
                Entry(thing).Get<NeoMemberStringWritable>("Tag").Set("tagged");
                entryId = Entry(thing).value!.id;
                Assert.DoesNotThrow(() => NeoGeneratedTypesSupport.ApplyVariant(
                    new SparseEntryValue(first, Entry(thing)),
                    first.GetOrCreateVariant<SparseEntryValue>("entry-variant")));
                AssertEntry(thing, "Sprite", "overridden");
                var stored = (ObjectMemberValue)first.saveValues[entryId];
                Assert.IsFalse(stored.hasInstanceAppliedVariant);
                Assert.IsNull(stored.instanceVariantId);
                saved = first.SerializeSaveData();
            }
            using NeoClient second = NeoTestSaveStack.ClientFromSchema(
                BuildConstructedUnorderedChildrenProjectData(),
                loadedSaveContent: saved);
            NeoMemberClassWritable reloaded = second.save.Get<NeoMemberClassWritable>("Thing");
            AssertEntry(reloaded, "Sprite", "overridden");
            Assert.AreEqual(entryId, Entry(reloaded).value!.id);
            string before = second.SerializeSaveData();
            NeoGeneratedTypesSupport.ApplyVariant(
                new SparseEntryValue(second, Entry(reloaded)),
                NeoGeneratedTypesSupport.ResolveBaseVariant<SparseEntryValue>(second, "entry-class"));
            Assert.AreEqual(before, second.SerializeSaveData());
            CollectionAssert.IsEmpty(second.FindUnlinkedSaveValueIds());
        }

        private static NeoMemberClassWritable Entry(NeoMemberClassWritable thing)
            => (NeoMemberClassWritable)thing.Get<NeoMemberList>("Children").Single();

        private static void AssertEntry(NeoMemberClassWritable thing, string name, string label)
        {
            NeoMemberClassWritable entry = Entry(thing);
            Assert.AreEqual("tagged", entry.Get<NeoMemberStringWritable>("Tag").value!.value);
            Assert.AreEqual(name, entry.Get<NeoMemberStringWritable>("Name").value!.value);
            Assert.AreEqual(label, entry.Get<NeoMemberStringWritable>("Label").value?.value);
        }

        private sealed class SparseEntryValue : NeoGeneratedClassValue
        {
            internal SparseEntryValue(
                NeoClient client,
                NeoMemberClassWritable node)
                : base(
                    client,
                    node,
                    "entry-class",
                    isReadOnly: false,
                    inheritedStorageOwnership: NeoValueOwnership.Save)
            {
            }

            internal static SparseEntryValue CreateWritable(
                NeoClient client,
                NeoMemberClassWritable node)
            {
                return new SparseEntryValue(client, node);
            }
        }

        [Test]
        public void NestedAggregateConstructorArgumentUsesDurableVirtualId()
        {
            const string ExternalArgumentId = "external-deep";
            const string UuidLookingLiteral =
                "12345678-1234-1234-1234-123456789abc";
            string nestedId;
            string deepId;
            string saved;
            using (NeoClient first = NeoTestSaveStack.ClientFromSchema(
                BuildNestedAggregateConstructorProjectData()))
            {
                NeoMemberClassWritable nested = first.save
                    .Get<NeoMemberClassWritable>("Thing")
                    .Get<NeoMemberClassWritable>("Holder")
                    .Get<NeoMemberClassWritable>("Nested");
                nestedId = nested.value!.id;
                deepId = nested.Get<NeoMemberClassWritable>("Deep").value!.id;
                string replayArgumentId = nested.value
                    .constructorArgs!["__arg_0__"]!.Value<string>();
                Assert.AreEqual(
                    deepId,
                    replayArgumentId,
                    "the virtual nested root must not retain its discarded Session constructor argument id");
                AssertAggregateReferenceArguments(
                    nested.value,
                    ExternalArgumentId,
                    UuidLookingLiteral);
                Assert.AreEqual(
                    nested.Get<NeoMemberList>("Items").value!.id,
                    nested.value.constructorArgs["__arg_3__"]!.Value<string>());
                Assert.AreEqual(
                    nested.Get<NeoMemberDictionary>("Labels").value!.id,
                    nested.value.constructorArgs["__arg_4__"]!.Value<string>());
                // A nested root stored at its virtual id, as SDKs before
                // 0.71.4 wrote one for ToVariant on a nested receiver.
                nested.value.instanceAppliedVariantId = "previous-variant";
                Assert.DoesNotThrow(() => first.StampVirtualInstanceVariant(
                    nested,
                    NeoValueOwnership.Save,
                    variantId: null,
                    rowValueId: null));

                var written = (ObjectMemberValue)first.saveValues[nestedId];
                Assert.AreEqual(
                    deepId,
                    written.constructorArgs!["__arg_0__"]!.Value<string>());
                AssertAggregateReferenceArguments(
                    written,
                    ExternalArgumentId,
                    UuidLookingLiteral);
                // Match the persisted sparse shape: construction-equal
                // collection fields are omitted, so replay must attach the
                // recorded aggregate arguments rather than read stored body
                // links that happen to mask a copied CLR value.
                written.value!.Remove("Items");
                written.value.Remove("Labels");
                first.RefreshVirtualInstanceVariant(
                    nested,
                    NeoValueOwnership.Save);
                Assert.AreEqual(
                    "item value",
                    ((NeoMemberStringWritable)nested
                        .Get<NeoMemberList>("Items")
                        .Single()).value!.value);
                Assert.AreEqual(
                    "label value",
                    ((NeoMemberStringWritable)((NeoMemberList)nested
                        .Get<NeoMemberDictionary>("Labels")
                        .Single().Value).Single()).value!.value);
                saved = first.SerializeSaveData();
            }

            using NeoClient second = NeoTestSaveStack.ClientFromSchema(
                BuildNestedAggregateConstructorProjectData(),
                loadedSaveContent: saved);
            NeoMemberClassWritable reloaded = second.save
                .Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberClassWritable>("Holder")
                .Get<NeoMemberClassWritable>("Nested");
            Assert.AreEqual(nestedId, reloaded.value!.id);
            AssertAggregateReferenceArguments(
                reloaded.value,
                ExternalArgumentId,
                UuidLookingLiteral);
            Assert.AreEqual(
                "item value",
                ((NeoMemberStringWritable)reloaded
                    .Get<NeoMemberList>("Items")
                    .Single()).value!.value);
            Assert.AreEqual(
                "label value",
                ((NeoMemberStringWritable)((NeoMemberList)reloaded
                    .Get<NeoMemberDictionary>("Labels")
                    .Single().Value).Single()).value!.value);
            Assert.AreEqual(
                5d,
                reloaded
                    .Get<NeoMemberClassWritable>("Deep")
                    .Get<NeoMemberIntWritable>("Count")
                    .value!.value);
        }

        [Test]
        public void SystemRootPropagatesItsNamespaceToVirtualChildren()
        {
            ProjectData data = BuildProjectData();
            ObjectMemberValue root = (ObjectMemberValue)data.values["thing-instance"];
            data.values.Remove(root.id);
            root.id = "system_thing-instance";
            data.values[root.id] = root;
            ((ObjectMemberValue)data.values["value-save"]).value!["Thing"] = root.id;

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            string countId = client.save
                .Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberIntWritable>("Count")
                .value!.id;

            Assert.AreEqual(
                "system_35f55577-5ef0-5bf5-861b-070aa19817f5",
                countId);
        }

        [Test]
        public void ExternalSaveApplyRebuildsSparseVirtualSpines()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(
                BuildNestedProjectData());
            NeoMemberClassWritable thing = client.save
                .Get<NeoMemberClassWritable>("Thing");
            NeoMemberClassWritable nested = thing
                .Get<NeoMemberClassWritable>("Nested");
            NeoMemberClassWritable deep = nested
                .Get<NeoMemberClassWritable>("Deep");
            string nestedId = nested.value!.id;
            string deepId = deep.value!.id;
            string countId = deep.Get<NeoMemberIntWritable>("Count").value!.id;

            JObject incoming = JObject.Parse(client.SerializeSaveData());
            var values = (JObject)incoming["values"]!;
            values[nestedId] = JObject.FromObject(ObjectValue(
                nestedId,
                "nested-class"));
            values[deepId] = JObject.FromObject(ObjectValue(
                deepId,
                "deep-class"));
            values[countId] = JObject.FromObject(new NumberMemberValue
            {
                id = countId,
                value = 73,
            });

            client.ApplyExternalSaveContent(incoming.ToString());

            Assert.AreEqual(
                73d,
                thing
                    .Get<NeoMemberClassWritable>("Nested")
                    .Get<NeoMemberClassWritable>("Deep")
                    .Get<NeoMemberIntWritable>("Count")
                    .value!.value);
        }

        [Test]
        public void ResolveValueRowReadsVirtualValuesForUntypedConsumers()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(BuildProjectData());
            NeoMemberIntWritable count = client.save
                .Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberIntWritable>("Count");

            NumberMemberValue row = (NumberMemberValue)client.ResolveValueRow(
                count.value!.id)!;

            Assert.AreEqual(5d, row.value);
            Assert.AreEqual(count.value.id, row.id);
        }

        [Test]
        public void VirtualUnorderedListRegistersItsEntriesAndContainment()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(
                BuildUnorderedListProjectData());
            NeoMemberList items = client.save
                .Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberList>("Items");

            string[] entryIds = items
                .Select(item => item.value!.id)
                .OrderBy(id => id, System.StringComparer.Ordinal)
                .ToArray();

            Assert.AreEqual(2, entryIds.Length);
            CollectionAssert.AreEqual(
                entryIds,
                client.GetUnorderedListEntryIds(items.value!.id).ToArray());
            foreach (string entryId in entryIds)
            {
                Assert.IsTrue(client.TryResolveContainerIdForValueId(
                    entryId,
                    out string? containerId));
                Assert.AreEqual(items.value.id, containerId);
                Assert.IsInstanceOf<StringMemberValue>(
                    client.ResolveValueRow(entryId));
            }
        }

        /// <summary>
        /// #254: a replayed List of a static Class entry beside an
        /// initializer-constructed one whose constructor computes
        /// <c>Label</c> from its argument. The constructed entry is attached
        /// through the deferred ownership import, so an unordered list has to
        /// receive it as a member there rather than among the staged rows.
        /// <paramref name="classDefault"/> false: the List member's own
        /// declaration default lists the entries. True: Neowyn's
        /// <c>Assets.Quests = new() { Core = [...] }</c> shape, where a Class
        /// member's default supplies the List as a stored row whose entries
        /// are its payload ids (ordered) or carry its <c>containerId</c>
        /// (unordered).
        /// </summary>
        [TestCase(NeoListKind.Ordered, false)]
        [TestCase(NeoListKind.Unordered, false)]
        [TestCase(NeoListKind.Ordered, true)]
        [TestCase(NeoListKind.Unordered, true)]
        public void ListDefaultReplaysStaticAndInitializerConstructedEntries(NeoListKind kind, bool classDefault)
        {
            ProjectData data = BuildConstructedUnorderedChildrenProjectData();
            data.constructors.Remove("thing-ctor");
            data.classes["thing-class"].constructorIds = null;
            ((ObjectMemberValue)data.values["thing-instance"]).instanceConstructorId = null;
            ((StringMember)data.members["entry-label"]).Format = NeoStringFormatKind.Plain;
            var children = (ListMember)data.members["thing-children"];
            children.ListKind = kind;
            children.indexes = new[]
            {
                new ListIndexDefinition { schemaKey = "Label", Kind = NeoListIndexKind.Unique },
            };
            string[] entryIds = { "static-entry", "computed-entry" };
            if (classDefault)
            {
                NeoSchemaClass holderClass = SchemaClass("holder-class", "Holder", NeoMemberStorage.Save);
                holderClass.schema["Children"] = children.id;
                data.classes[holderClass.id] = holderClass;
                NeoSchemaClass thingClass = data.classes["thing-class"];
                thingClass.schema.Remove("Children");
                thingClass.schema["Holder"] = "thing-holder";
                ClassMember holder = ClassPlacement("thing-holder", "Holder", holderClass.id, NeoMemberStorage.Save);
                holder.defaultValue = new ObjectMemberValueBase
                {
                    value = new Dictionary<string, string> { ["Children"] = "stored-children" },
                };
                data.members[holder.id] = holder;
                data.values["stored-children"] = new ArrayMemberValue
                {
                    id = "stored-children",
                    value = kind == NeoListKind.Unordered ? Array.Empty<string>() : entryIds,
                };
            }
            else
            {
                children.defaultValue = new ArrayMemberValueBase { value = entryIds };
            }
            data.values["static-entry"] = ObjectValue(
                "static-entry",
                "entry-class",
                new Dictionary<string, string> { ["Label"] = "static-entry-label" });
            data.values["static-entry-label"] = new StringMemberValue
            {
                id = "static-entry-label",
                value = "static",
            };
            data.values["computed-entry"] = new NullMemberValue
            {
                id = "computed-entry",
                init = new InitializerBody
                {
                    code = "new Entry(\"computed\")",
                    compiled = new FunctionWithReturnType
                    {
                        compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                        parameters = Array.Empty<Variable>(),
                        typeInfo = ClassType("entry-class"),
                        instructions = new Instruction[]
                        {
                            new ReturnInstruction
                            {
                                type = InstructionKind.Return,
                                pointer = EntryConstruction("computed"),
                            },
                        },
                    },
                },
            };

            if (classDefault && kind == NeoListKind.Unordered)
            {
                foreach (string entryId in entryIds)
                    data.values[entryId].containerId = "stored-children";
            }

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoMemberClassWritable thing = client.save.Get<NeoMemberClassWritable>("Thing");
            NeoMemberList list = (classDefault ? thing.Get<NeoMemberClassWritable>("Holder") : thing)
                .Get<NeoMemberList>("Children");
            string listId = list.value!.id;
            if (classDefault)
                Assert.AreNotEqual("stored-children", listId, "the replay clones the stored default list");
            var entries = list.Cast<NeoMemberClassWritable>().ToArray();
            CollectionAssert.AreEquivalent(
                new[] { "static", "computed" },
                entries.Select(entry => entry.Get<NeoMemberStringWritable>("Label").value!.value));
            if (kind == NeoListKind.Unordered)
            {
                CollectionAssert.AreEquivalent(
                    entries.Select(entry => entry.value!.id),
                    client.GetUnorderedListEntryIds(listId));
                foreach (NeoMemberClassWritable entry in entries)
                {
                    Assert.IsTrue(client.TryResolveContainerIdForValueId(
                        entry.value!.id,
                        out string? containerId));
                    Assert.AreEqual(listId, containerId);
                }
            }

            var context = new NSGetterEvaluator.Context(
                client,
                thisValue: null,
                rootValue: null,
                valueOwnership: NeoValueOwnership.Save);
            object? byLabel = NSGetterEvaluator.Evaluate(
                new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = Array.Empty<Variable>(),
                    typeInfo = ClassType("entry-class"),
                    instructions = new Instruction[]
                    {
                        new ReturnInstruction
                        {
                            type = InstructionKind.Return,
                            pointer = new FunctionPointer
                            {
                                type = PointerKind.Function,
                                function = new ListIndexFunction
                                {
                                    type = FunctionKind.ListIndex,
                                    info = new FunctionListIndexInfo
                                    {
                                        collectionPointer = new ReferencePointer
                                        {
                                            type = PointerKind.Reference,
                                            valueId = listId,
                                        },
                                        listMemberId = children.id,
                                        schemaKey = "Label",
                                        unique = true,
                                        keyKind = ListIndexKeyKind.String,
                                        keyPointer = StringLiteral("computed"),
                                    },
                                },
                            },
                        },
                    },
                },
                context);
            Assert.AreEqual(
                entries.Single(entry => entry.Get<NeoMemberStringWritable>("Label").value!.value == "computed").value!.id,
                NSGetterEvaluator.FindRowIdByReference(byLabel, context));
        }

        [Test]
        public void UnsetTombstonesAnOmittedMemberOnASparseRoot()
        {
            ProjectData data = BuildProjectData();
            ((IntMember)data.members["thing-count"]).DeclaredRequirement = NeoMemberRequirementKind.Optional;
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoMemberClassWritable thing =
                client.save.Get<NeoMemberClassWritable>("Thing");
            string virtualId = thing.Get<NeoMemberIntWritable>("Count").value!.id;

            thing.Unset("Count");

            // The omitted member is virtual, so its stable id lives only in the
            // instance index. Reading presence off the sparse body alone makes
            // Unset — and therefore every generated `property = null` — a
            // silent no-op on a constructed instance.
            Assert.IsTrue(
                client.saveValues.TryGetValue(virtualId, out MemberValue? row),
                "Unset must tombstone the omitted member at its virtual id.");
            Assert.IsTrue(row!.IsRemoved);
            Assert.IsTrue(thing.TryGet("Count", out NeoMemberIntWritable? refetched));
            Assert.IsNull(refetched!.value);
        }

        [Test]
        public void AssigningAnOmittedUnorderedListKeepsItsVirtualId()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(
                BuildUnorderedListProjectData());
            NeoMemberClassWritable thing =
                client.save.Get<NeoMemberClassWritable>("Thing");
            string virtualListId = thing.Get<NeoMemberList>("Items").value!.id;

            NeoGeneratedTypesSupport.SetValue(
                thing,
                "Items",
                NeoValueWritePayload.FromValue(new[] { "thing-item-a" }));

            // The unordered whole-list assignment bypasses the virtual-child
            // lookup the scalar path uses, so it minted a fresh random id and
            // materialized the spine. Both runtimes must land the same write at
            // the same deterministic id, and the root must stay sparse.
            Assert.AreEqual(
                virtualListId,
                thing.Get<NeoMemberList>("Items").value!.id);
            Assert.IsFalse(thing.value!.value!.ContainsKey("Items"));
        }

        // A NeoScript member write is an ordinary instance write: the value it
        // names is its own instance whether or not it has been materialized
        // yet, and writing it is what materializes it. The write target
        // therefore resolves the bound child body-then-virtual, exactly like
        // `SetSerializedValue`, and lands at the deterministic virtual id the
        // web writes to. The variant-Apply pin path was taught the same layer
        // in the same change — see P67VariantIRTests'
        // VariantApply_ReappliedClosureWriteToAnOmittedMemberClearsItsPin.
        [Test]
        public void NeoScriptAssignmentWritesAnOmittedMemberAtItsVirtualId()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(BuildProjectData());
            string virtualId = client.save
                .Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberIntWritable>("Count")
                .value!.id;

            var ctx = new NSGetterEvaluator.Context(client, null, null);
            Dictionary<string, object?> root = NeoScriptRuntimeRoot(client, ctx);
            ctx = ctx.WithRoot(root);
            var action = new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = System.Array.Empty<Variable>(),
                typeInfo = new PrimitiveTypeInfo
                {
                    type = MemberKind.Null,
                    required = true,
                },
                instructions = new Instruction[]
                {
                    new AssignInstruction
                    {
                        type = InstructionKind.Assign,
                        target = new WriteTarget
                        {
                            pointer = PointerKeyOf(
                                PointerKeyOf(
                                    PointerKeyOf(RootPointer(), "Save"),
                                    "Thing"),
                                "Count"),
                            typeInfo = IntTypeInfo(),
                            writability = WritabilityKind.Runtime,
                        },
                        operatorValue = "=",
                        pointer = IntLiteral(9),
                    },
                },
            };

            NeoScriptExecutor.Execute(
                client,
                action,
                new Dictionary<string, object?> { ["__root__"] = root },
                ctx);

            // Body-only resolution made the write mint a fresh random id and
            // materialize the spine instead of shadowing the deterministic
            // virtual id both runtimes agree on.
            NeoMemberIntWritable count = client.save
                .Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberIntWritable>("Count");
            Assert.AreEqual(virtualId, count.value!.id);
            Assert.AreEqual(9d, count.value.value);
            // Only the member that changed materializes; the root stays sparse.
            Assert.IsFalse(
                client.save.Get<NeoMemberClassWritable>("Thing")
                    .value!.value!.ContainsKey("Count"),
                "a write to one omitted member must not materialize the key on the root");
        }

        /// <summary>
        /// P62 §3.2 x P75 §6 — <c>action += listener</c> reads the current
        /// listener set through the write target before writing the merged
        /// set back. On a sparse root the action member is omitted, so a
        /// body-only read answers null and the merged set silently DROPS every
        /// listener the construction installed; the subscription then lands at
        /// a fresh random id instead of the action's deterministic virtual one.
        /// </summary>
        [Test]
        public void NeoScriptActionSubscriptionKeepsAnOmittedMembersConstructedListeners()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(
                BuildActionProjectData());
            NeoMemberClassWritable thing =
                client.save.Get<NeoMemberClassWritable>("Thing");
            string virtualActionId = thing.Get<NeoMemberAction>("OnPing").value!.id;
            var untouchedCount = thing.Get<NeoMemberIntWritable>("Count").value;

            var ctx = new NSGetterEvaluator.Context(client, null, null);
            Dictionary<string, object?> root = NeoScriptRuntimeRoot(client, ctx);
            ctx = ctx.WithRoot(root);
            var body = new FunctionWithReturnType
            {
                parameters = System.Array.Empty<Variable>(),
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                typeInfo = new VoidTypeInfo
                {
                    type = MemberKind.Void,
                    required = true,
                },
                instructions = new Instruction[]
                {
                    new AddActionListenerInstruction
                    {
                        type = InstructionKind.AddActionListener,
                        target = new WriteTarget
                        {
                            pointer = PointerKeyOf(
                                PointerKeyOf(
                                    PointerKeyOf(RootPointer(), "Save"),
                                    "Thing"),
                                "OnPing"),
                            typeInfo = ActionTypeInfo(),
                            writability = WritabilityKind.Save,
                        },
                        listener = ListenerPointer("thing-late"),
                    },
                },
            };

            NeoScriptExecutor.Execute(
                client,
                body,
                new Dictionary<string, object?> { ["__root__"] = root },
                ctx);

            Assert.AreSame(untouchedCount, thing.Get<NeoMemberIntWritable>("Count").value,
                "Changing listeners must retain unrelated constructor defaults.");
            NeoMemberAction subscribed = client.save
                .Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberAction>("OnPing");
            Assert.AreEqual(
                virtualActionId,
                subscribed.value!.id,
                "the subscription must land at the action's deterministic virtual id");
            CollectionAssert.AreEqual(
                new[] { "thing-early", "thing-late" },
                subscribed.value.value!.listeners
                    .Select(listener => listener.memberId)
                    .ToArray(),
                "`+=` must compose with the constructor-installed listener set");
        }

        [Test]
        public void SparseReplayFillsAnOmittedDefaultedConstructorArgument()
        {
            ProjectData data = BuildProjectData();
            ObjectMemberValue root = (ObjectMemberValue)data.values["thing-instance"];
            root.instanceConstructorId = "thing-ctor";
            root.constructorArgs = new Dictionary<string, JToken?>();
            data.classes["thing-class"].constructorIds = new[] { "thing-ctor" };
            var optional = new FunctionArgumentTypeInfo
            {
                name = "Label",
                type = MemberKind.String,
                required = true,
                defaultValue = new ParameterDefaultValue { value = "default" },
            };
            data.constructors = new Dictionary<string, ConstructorRecord>
            {
                ["thing-ctor"] = new ConstructorRecord
                {
                    id = "thing-ctor",
                    projectId = "p75-project",
                    classId = "thing-class",
                    argumentTypes = new[] { optional },
                    action = new FunctionWithReturnType
                    {
                        compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                        parameters = new[]
                        {
                            new Variable
                            {
                                id = "__this__",
                                typeInfo = new ClassTypeInfo
                                {
                                    type = MemberKind.Class,
                                    required = true,
                                    classId = "thing-class",
                                },
                            },
                            new Variable
                            {
                                id = "__root__",
                                typeInfo = new ClassTypeInfo
                                {
                                    type = MemberKind.Class,
                                    required = true,
                                    classId = "save-root-class",
                                },
                            },
                            new Variable { id = "__arg_0__", typeInfo = optional },
                        },
                        typeInfo = new PrimitiveTypeInfo
                        {
                            type = MemberKind.Null,
                            required = true,
                        },
                        instructions = System.Array.Empty<Instruction>(),
                    },
                },
            };

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);

            Assert.AreEqual(
                5d,
                client.save
                    .Get<NeoMemberClassWritable>("Thing")
                    .Get<NeoMemberIntWritable>("Count")
                    .value!.value);
        }

        [Test]
        public void ConstructorProvenanceRoundTripsExplicitImplicitNull()
        {
            const string json = @"{
  'id':'instance',
  'classId':'thing-class',
  'value':{},
  'constructorArgs':{},
  'instanceConstructorId':null,
  'createdAt':'2026-08-22T00:00:00.000Z',
  'updatedAt':'2026-08-22T00:00:00.000Z'
}";
            MemberValue row = Newtonsoft.Json.JsonConvert
                .DeserializeObject<MemberValue>(json)!;

            Assert.IsTrue(row.hasInstanceConstructorId);
            Assert.IsNull(row.instanceConstructorId);
            StringAssert.Contains(
                "\"instanceConstructorId\":null",
                Newtonsoft.Json.JsonConvert.SerializeObject(row));
        }

        [Test]
        public void DetachedAuthoredSparseRootDoesNotExecuteItsConstructor()
        {
            ProjectData data = BuildProjectData();
            ObjectMemberValue orphan = ObjectValue("orphan-instance", "thing-class");
            orphan.constructorArgs = new Dictionary<string, JToken?>();
            orphan.instanceConstructorId = null;
            data.values[orphan.id] = orphan;

            orphan.instanceConstructorId = "must-not-execute";
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            Assert.AreEqual(5d, client.save.Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberIntWritable>("Count").value!.value);
        }

        [Test]
        public void RuntimeConstructionStampsTheCanonicalProvenancePair()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(BuildProjectData());

            NeoMemberClassWritable constructed =
                NeoGeneratedTypesSupport.EvaluateDeclaredConstructor(
                    client,
                    "thing-class",
                    constructorId: null,
                    Array.Empty<NeoDeclaredConstructorArgument>());

            ObjectMemberValue row = constructed.value!;
            Assert.IsTrue(
                row.hasInstanceConstructorId,
                "An implicitly constructed row must carry an EXPLICIT null constructor id.");
            Assert.IsNull(row.instanceConstructorId);
            Assert.IsNotNull(row.constructorArgs);
            Assert.AreEqual(0, row.constructorArgs!.Count);
            Assert.IsTrue(NeoClient.IsVirtualInstanceRoot(row));
            StringAssert.Contains(
                "\"instanceConstructorId\":null",
                Newtonsoft.Json.JsonConvert.SerializeObject(row));
        }

        [Test]
        public void ConstructorArgsWithoutAConstructorStampFailClosed()
        {
            Newtonsoft.Json.JsonSerializationException error = Assert.Throws<
                Newtonsoft.Json.JsonSerializationException>(() =>
                Newtonsoft.Json.JsonConvert.DeserializeObject<ObjectMemberValue>(@"{
  'id':'thing-instance',
  'classId':'thing-class',
  'value':{},
  'constructorArgs':{},
  'createdAt':'2026-08-22T00:00:00.000Z',
  'updatedAt':'2026-08-22T00:00:00.000Z'
}".Replace('\'', '"')))!;

            StringAssert.Contains(
                "without a constructor or variant discriminator",
                error.Message);
        }

        [Test]
        public void ConstructorStampWithoutArgumentsFailsClosed()
        {
            Newtonsoft.Json.JsonSerializationException error = Assert.Throws<
                Newtonsoft.Json.JsonSerializationException>(() =>
                Newtonsoft.Json.JsonConvert.DeserializeObject<ObjectMemberValue>(@"{
  'id':'thing-instance',
  'classId':'thing-class',
  'value':{},
  'instanceConstructorId':'thing-ctor',
  'createdAt':'2026-08-22T00:00:00.000Z',
  'updatedAt':'2026-08-22T00:00:00.000Z'
}".Replace('\'', '"')))!;

            StringAssert.Contains(
                "names a constructor without a 'constructorArgs' object",
                error.Message);
        }

        [Test]
        public void ExplicitImplicitConstructorNeedsNoArgumentMap()
        {
            ObjectMemberValue row = Newtonsoft.Json.JsonConvert
                .DeserializeObject<ObjectMemberValue>(@"{
  'id':'thing-instance',
  'classId':'thing-class',
  'value':{},
  'instanceConstructorId':null,
  'createdAt':'2026-08-22T00:00:00.000Z',
  'updatedAt':'2026-08-22T00:00:00.000Z'
}".Replace('\'', '"'))!;

            Assert.IsTrue(row.hasInstanceConstructorId);
            Assert.IsNull(row.instanceConstructorId);
            Assert.IsNull(row.constructorArgs);
        }

        [Test]
        public void VariantCanCarryArgumentsWithoutAConstructorStamp()
        {
            ObjectMemberValue row = Newtonsoft.Json.JsonConvert
                .DeserializeObject<ObjectMemberValue>(@"{
  'id':'thing-instance',
  'classId':'thing-class',
  'value':{},
  'constructorArgs':{'parameter-id':4},
  'instanceVariantId':'thing-variant',
  'createdAt':'2026-08-22T00:00:00.000Z',
  'updatedAt':'2026-08-22T00:00:00.000Z'
}".Replace('\'', '"'))!;

            Assert.AreEqual("thing-variant", row.instanceVariantId);
            Assert.AreEqual(4, row.constructorArgs!["parameter-id"]!.Value<int>());
        }

        [Test]
        public void VariantRowWithoutVariantFailsClosed()
        {
            Newtonsoft.Json.JsonSerializationException error = Assert.Throws<
                Newtonsoft.Json.JsonSerializationException>(() =>
                Newtonsoft.Json.JsonConvert.DeserializeObject<ObjectMemberValue>(@"{
  'id':'thing-instance',
  'classId':'thing-class',
  'value':{},
  'instanceVariantRowValueId':'thing-variant-row',
  'createdAt':'2026-08-22T00:00:00.000Z',
  'updatedAt':'2026-08-22T00:00:00.000Z'
}".Replace('\'', '"')))!;

            StringAssert.Contains(
                "without 'instanceVariantId'",
                error.Message);
        }

        [Test]
        public void AppliedVariantRowWithoutAppliedVariantFailsClosed()
        {
            Newtonsoft.Json.JsonSerializationException error = Assert.Throws<
                Newtonsoft.Json.JsonSerializationException>(() =>
                Newtonsoft.Json.JsonConvert.DeserializeObject<ObjectMemberValue>(@"{
  'id':'thing-instance',
  'classId':'thing-class',
  'value':{},
  'instanceAppliedVariantRowValueId':'thing-variant-row',
  'createdAt':'2026-08-22T00:00:00.000Z',
  'updatedAt':'2026-08-22T00:00:00.000Z'
}".Replace('\'', '"')))!;

            StringAssert.Contains(
                "without 'instanceAppliedVariantId'",
                error.Message);
        }

        [Test]
        public void ExplicitParameterlessConstructorRejectsArguments()
        {
            Newtonsoft.Json.JsonSerializationException error = Assert.Throws<
                Newtonsoft.Json.JsonSerializationException>(() =>
                Newtonsoft.Json.JsonConvert.DeserializeObject<ObjectMemberValue>(@"{
  'id':'thing-instance',
  'classId':'thing-class',
  'value':{},
  'constructorArgs':{'parameter-id':4},
  'instanceConstructorId':null,
  'createdAt':'2026-08-22T00:00:00.000Z',
  'updatedAt':'2026-08-22T00:00:00.000Z'
}".Replace('\'', '"')))!;

            StringAssert.Contains(
                "implicit parameterless constructor",
                error.Message);
        }

        /// <summary>
        /// A row with no recipe gains the implicit constructor pair with its
        /// applied layer, so retiring that layer leaves a valid P75 root. The
        /// save carries the retirement as an explicit null, which is what lets
        /// a sparse save entry retire an authored applied layer.
        /// </summary>
        [Test]
        public void RetiringAnAppliedVariantKeepsTheInstanceExpanding()
        {
            ProjectData data = BuildProjectData();
            AddThingVariant(data);
            var authored = (ObjectMemberValue)data.values["thing-instance"];
            data.values["thing-instance"] = ObjectValue(authored.id, authored.classId!);

            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoMemberClassWritable thing = client.save
                .Get<NeoMemberClassWritable>("Thing");
            Assert.IsTrue(client.StampVirtualInstanceVariant(
                thing,
                NeoValueOwnership.Save,
                "thing-variant",
                rowValueId: null));
            var stamped = (JObject)JObject.Parse(client.SerializeSaveData())["values"]!["thing-instance"]!;
            Assert.AreEqual("thing-variant", stamped.Value<string>("instanceAppliedVariantId"));
            Assert.IsFalse(stamped.ContainsKey("instanceVariantId"), "ToVariant never records a construction.");

            client.StampVirtualInstanceVariant(
                thing,
                NeoValueOwnership.Save,
                variantId: null,
                rowValueId: null);

            NeoMemberIntWritable count = thing.Get<NeoMemberIntWritable>("Count");
            Assert.AreEqual(5d, count.value!.value);
            string virtualId = count.value.id;

            string content = client.SerializeSaveData();
            var written = (JObject)JObject.Parse(content)["values"]!["thing-instance"]!;
            Assert.IsTrue(
                written.TryGetValue("instanceConstructorId", out JToken? stampedId),
                "Retiring the applied layer must leave the row a valid P75 root.");
            Assert.AreEqual(JTokenType.Null, stampedId!.Type);
            Assert.IsNotNull(written["constructorArgs"]);
            Assert.IsTrue(written.TryGetValue("instanceAppliedVariantId", out JToken? applied));
            Assert.AreEqual(JTokenType.Null, applied!.Type);

            client.ApplyExternalSaveContent(content);

            NeoMemberIntWritable reapplied = client.save
                .Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberIntWritable>("Count");
            Assert.AreEqual(5d, reapplied.value!.value);
            Assert.AreEqual(virtualId, reapplied.value.id);
        }

        [Test]
        public void NullClassAssignmentRemovesOwnedSparseChildrenBeforeSaveReload()
        {
            var data = BuildNestedProjectData();
            ((ClassMember)data.members["thing-member"]).Requirement = NeoMemberRequirementKind.Optional;
            string saved;
            using (var client = NeoTestSaveStack.ClientFromSchema(data))
            {
                var thing = client.save.Get<NeoMemberClassWritable>("Thing");
                var nested = thing.Get<NeoMemberClassWritable>("Nested");
                var nestedRow = (ObjectMemberValue)client.CloneRowForWrite(nested.value!);
                client.SetSaveValue(nestedRow);
                var thingRow = (ObjectMemberValue)client.CloneRowForWrite(thing.value!);
                thingRow.value!["Nested"] = nestedRow.id;
                client.SetSaveValue(thingRow);
                using var secondProjection = new NeoMemberClassWritable(client, nested.member, nestedRow.id, NeoValueOwnership.Save);
                var ctx = new NSGetterEvaluator.Context(client, null, null);
                var root = NeoScriptRuntimeRoot(client, ctx);
                ctx = ctx.WithRoot(root);
                var classType = new ClassTypeInfo { type = MemberKind.Class, classId = "thing-class", required = false };
                Assert.IsNotNull(NSGetterEvaluator.EvaluatePointer(
                    PointerKeyOf(PointerKeyOf(RootPointer(), "Save"), "Thing"),
                    new Dictionary<string, object?> { ["__root__"] = root }, ctx));
                NeoScriptExecutor.Execute(client, new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = Array.Empty<Variable>(),
                    typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                    instructions = new Instruction[] { new AssignInstruction
                    {
                        type = InstructionKind.Assign, operatorValue = "=",
                        target = new WriteTarget
                        {
                            pointer = PointerKeyOf(PointerKeyOf(RootPointer(), "Save"), "Thing"),
                            typeInfo = classType, writability = WritabilityKind.Save,
                        },
                        pointer = new ValuePointer { type = PointerKind.Value, value = new Value
                            { typeInfo = classType, value = JValue.CreateNull() } },
                    } },
                }, new Dictionary<string, object?> { ["__root__"] = root }, ctx);
                Assert.IsNull(NSGetterEvaluator.EvaluatePointer(
                    PointerKeyOf(PointerKeyOf(RootPointer(), "Save"), "Thing"),
                    new Dictionary<string, object?> { ["__root__"] = root }, ctx));
                Assert.IsFalse(client.saveValues.ContainsKey(nestedRow.id));
                Assert.IsTrue(nested.isDisposed, "Superseded cache entries may still have live subscribers.");
                Assert.IsTrue(secondProjection.isDisposed);
                saved = client.SerializeSaveData();
            }
            using var reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            Assert.IsNull(reopened.save.Get<NeoMemberClassWritable>("Thing").value?.value);
        }

        // A host write of null keeps the slot's row id, so nothing else frees
        // what the replaced instance owned (the NeoScript path above).
        [Test]
        public void HostNullClassAssignmentReleasesOwnedChildrenBeforeSaveReload()
        {
            var data = BuildHostSlotProjectData();
            ((ClassMember)data.members["thing-member"]).Requirement = NeoMemberRequirementKind.Optional;
            string saved;
            using (var client = NeoTestSaveStack.ClientFromSchema(data))
            {
                string countId = WriteDeepCount(client.save.Get<NeoMemberClassWritable>("Thing"));
                client.save.SetSerializedValue("Thing", null);
                AssertReleased(client, countId);
                saved = client.SerializeSaveData();
            }
            using var reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            Assert.IsNull(reopened.save.Get<NeoMemberClassWritable>("Thing").value?.value);
        }

        [Test]
        public void HostNullListEntryReleasesOwnedChildrenBeforeSaveReload()
        {
            var data = BuildHostSlotProjectData();
            string saved;
            using (var client = NeoTestSaveStack.ClientFromSchema(data))
            {
                var things = client.save.Get<NeoMemberListWritable>("Things");
                things.AddSerialized(NeoValueWritePayload.FromValue(new Dictionary<string, string>()));
                string countId = WriteDeepCount((NeoMemberClassWritable)things[0]);
                things.SetSerialized(0, null);
                AssertReleased(client, countId);
                saved = client.SerializeSaveData();
            }
            using var reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            var reloaded = reopened.save.Get<NeoMemberListWritable>("Things");
            Assert.AreEqual(1, reloaded.Count);
            Assert.IsNull(((NeoMemberClassWritable)reloaded[0]).value?.value);
        }

        [Test]
        public void HostNullDictionaryEntryReleasesOwnedChildrenBeforeSaveReload()
        {
            var data = BuildHostSlotProjectData();
            string saved;
            using (var client = NeoTestSaveStack.ClientFromSchema(data))
            {
                var things = client.save.Get<NeoMemberDictionaryWritable>("ThingsByKey");
                things.SetSerialized("a", NeoValueWritePayload.FromValue(new Dictionary<string, string>()));
                string countId = WriteDeepCount((NeoMemberClassWritable)things["a"]);
                things.SetSerialized("a", null);
                AssertReleased(client, countId);
                saved = client.SerializeSaveData();
            }
            using var reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            Assert.IsNull(((NeoMemberClassWritable)reopened.save.Get<NeoMemberDictionaryWritable>("ThingsByKey")["a"]).value?.value);
        }

        // Assigning a Class value rebinds the field to another row through
        // the parent row (NeoScript `this.Color = item.Color`, or a generated
        // setter). Field watchers hear about the field exactly once, not just
        // an unkeyed parent change. A stored Partial row has neither a child
        // nor a virtual row for the absent field, so NeoScript links it
        // instead of rebinding it.
        [TestCase(true, false)]
        [TestCase(false, false)]
        [TestCase(true, true)]
        [TestCase(false, true)]
        public void ClassReassignmentReportsTheReboundFieldOnce(bool script, bool partial)
        {
            ProjectData data = BuildReboundFieldProjectData();
            if (partial)
            {
                ((ClassMember)data.members["thing-member"]).Payload = NeoMemberPayloadKind.Partial;
                data.values["thing-instance"] = ObjectValue("thing-instance", "thing-class");
            }
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            var thing = client.save.Get<NeoMemberClassWritable>("Thing");
            string? before = BoundRowId(thing, "Nested");
            Assert.AreEqual(partial, before is null, "Only the Partial row leaves the field unbound.");
            Assert.AreEqual(!partial, client.TryGetVirtualClassChildValueId(thing.value!.id, "Nested", out _),
                "NeoScript rebinds the sparse root's virtual child, but links the Partial row's missing field.");
            List<string?> changed = RecordChangedKeys(thing);

            if (script)
                AssignPreset(client, "Nested");
            else
                thing.SetSerializedValue("Nested", NeoValueWritePayload.FromValueReference("asset-preset"));

            Assert.IsNotNull(BoundRowId(thing, "Nested"));
            Assert.AreNotEqual(before, BoundRowId(thing, "Nested"), "The field is bound to another row.");
            CollectionAssert.AreEqual(new[] { "Nested" }, changed.Where(key => key is not null), string.Join(", ", changed));
        }

        // A field watcher can rebind a field, including the setter's own,
        // while the setter is still reporting. Each rebind is reported.
        [TestCase("Other")]
        [TestCase("Nested")]
        public void ReentrantRebindIsReported(string target)
        {
            ProjectData data = BuildReboundFieldProjectData();
            data.classes["thing-class"].schema["Other"] = "thing-other";
            data.members["thing-other"] = new ClassMember
            {
                id = "thing-other",
                projectId = "p75-project",
                name = "Other",
                kind = MemberKind.Class,
                DeclaredClassId = "nested-class",
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new ObjectMemberValueBase { value = new Dictionary<string, string>() },
            };
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            var thing = client.save.Get<NeoMemberClassWritable>("Thing");
            List<string?> changed = RecordChangedKeys(thing);
            string? reported = null;
            thing.OnChanged += member =>
            {
                if (reported is not null || !thing.TryGetSchemaKeyForChild(member, out string? key) || key != "Nested")
                    return;
                reported = BoundRowId(thing, "Nested");
                AssignPreset(client, target, "OtherPreset");
            };

            thing.SetSerializedValue("Nested", NeoValueWritePayload.FromValueReference("asset-preset"));

            CollectionAssert.AreEqual(new[] { "Nested", target }, changed.Where(key => key is not null), string.Join(", ", changed));
            if (target == "Nested")
                Assert.AreNotEqual(reported, BoundRowId(thing, "Nested"), "The watcher's rebind wins.");
        }

        // Removing a field rebinds it to its default row.
        [Test]
        public void RemoveReportsTheRemovedFieldOnce()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(BuildReboundFieldProjectData());
            var thing = client.save.Get<NeoMemberClassWritable>("Thing");
            thing.SetSerializedValue("Nested", NeoValueWritePayload.FromValueReference("asset-preset"));
            List<string?> changed = RecordChangedKeys(thing);

            thing.Remove("Nested");

            CollectionAssert.AreEqual(new[] { "Nested" }, changed.Where(key => key is not null), string.Join(", ", changed));
        }

        private static ProjectData BuildReboundFieldProjectData()
        {
            ProjectData data = BuildNestedProjectData();
            data.classes["assets-root-class"].schema["Preset"] = "assets-preset";
            data.members["assets-preset"] = new ClassMember
            {
                id = "assets-preset",
                projectId = "p75-project",
                name = "Preset",
                kind = MemberKind.Class,
                DeclaredClassId = "nested-class",
                Requirement = NeoMemberRequirementKind.Required,
            };
            ((ObjectMemberValue)data.values["value-assets"]).value!["Preset"] = "asset-preset";
            data.values["asset-preset"] = ObjectValue("asset-preset", "nested-class");
            data.classes["assets-root-class"].schema["OtherPreset"] = "assets-other-preset";
            data.members["assets-other-preset"] = new ClassMember
            {
                id = "assets-other-preset",
                projectId = "p75-project",
                name = "OtherPreset",
                kind = MemberKind.Class,
                DeclaredClassId = "nested-class",
                Requirement = NeoMemberRequirementKind.Required,
            };
            ((ObjectMemberValue)data.values["value-assets"]).value!["OtherPreset"] = "asset-other-preset";
            data.values["asset-other-preset"] = ObjectValue("asset-other-preset", "nested-class");
            return data;
        }

        private static string? BoundRowId(NeoMemberClassWritable node, string key) =>
            node.FirstOrDefault(pair => pair.Key == key).Value?.value?.id;

        private static List<string?> RecordChangedKeys(NeoMemberClassWritable node)
        {
            var changed = new List<string?>();
            node.OnChanged += member => changed.Add(node.TryGetSchemaKeyForChild(member, out string? key) ? key : null);
            return changed;
        }

        private static void AssignPreset(NeoClient client, string key, string preset = "Preset")
        {
            ExecuteSaveInstruction(client, new AssignInstruction
            {
                type = InstructionKind.Assign,
                operatorValue = "=",
                target = new WriteTarget
                {
                    pointer = PointerKeyOf(SavePointer("Thing"), key),
                    typeInfo = new ClassTypeInfo { type = MemberKind.Class, classId = "nested-class", required = true },
                    writability = WritabilityKind.Save,
                },
                pointer = PointerKeyOf(PointerKeyOf(RootPointer(), "Assets"), preset),
            });
        }

        // NeoScript assignment also replaces the slot's row at its id, and a
        // pin under a sparse slot is only in the root's footprint.
        [Test]
        public void ScriptNullClassAssignmentReleasesSparseOverridesBeforeSaveReload()
        {
            var data = BuildHostSlotProjectData();
            ((ClassMember)data.members["thing-member"]).Requirement = NeoMemberRequirementKind.Optional;
            var thingType = new ClassTypeInfo { type = MemberKind.Class, classId = "thing-class", required = false };
            string saved;
            using (var client = NeoTestSaveStack.ClientFromSchema(data))
            {
                string countId = WriteDeepCount(client.save.Get<NeoMemberClassWritable>("Thing"));
                ExecuteSaveAssignment(client, SavePointer("Thing"), thingType, JValue.CreateNull());
                AssertReleased(client, countId);
                saved = client.SerializeSaveData();
            }
            using var reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            Assert.IsNull(reopened.save.Get<NeoMemberClassWritable>("Thing").value?.value);
        }

        [Test]
        public void ScriptListAssignmentReleasesReplacedEntriesBeforeSaveReload()
        {
            var data = BuildHostSlotProjectData();
            string saved;
            using (var client = NeoTestSaveStack.ClientFromSchema(data))
            {
                var things = client.save.Get<NeoMemberListWritable>("Things");
                things.AddSerialized(NeoValueWritePayload.FromValue(new Dictionary<string, string>()));
                string countId = WriteDeepCount((NeoMemberClassWritable)things[0]);
                ExecuteSaveAssignment(client, SavePointer("Things"), ThingCollectionType(MemberKind.List), new JArray());
                AssertReleased(client, countId);
                saved = client.SerializeSaveData();
            }
            using var reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            Assert.AreEqual(0, reopened.save.Get<NeoMemberListWritable>("Things").Count);
        }

        [Test]
        public void ScriptNullListIndexReleasesReplacedEntryBeforeSaveReload()
        {
            var data = BuildHostSlotProjectData();
            var thingType = new ClassTypeInfo { type = MemberKind.Class, classId = "thing-class", required = false };
            string saved;
            using (var client = NeoTestSaveStack.ClientFromSchema(data))
            {
                var things = client.save.Get<NeoMemberListWritable>("Things");
                things.AddSerialized(NeoValueWritePayload.FromValue(new Dictionary<string, string>()));
                string countId = WriteDeepCount((NeoMemberClassWritable)things[0]);
                var index = new KeyOfPointer
                {
                    type = PointerKind.KeyOf,
                    keyOf = new KeyOf
                    {
                        pointer = SavePointer("Things"),
                        key = new ValuePointer
                        {
                            type = PointerKind.Value,
                            value = new Value
                            {
                                typeInfo = new PrimitiveTypeInfo { type = MemberKind.Int, required = true },
                                value = new JValue(0)
                            }
                        },
                    }
                };
                ExecuteSaveAssignment(client, index, thingType, JValue.CreateNull());
                AssertReleased(client, countId);
                saved = client.SerializeSaveData();
            }
            using var reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            Assert.IsNull(((NeoMemberClassWritable)reopened.save.Get<NeoMemberListWritable>("Things")[0]).value?.value);
        }

        [Test]
        public void ScriptNullDictionaryAssignmentReleasesEntriesBeforeSaveReload()
        {
            var data = BuildHostSlotProjectData();
            ((DictionaryMember)data.members["things-by-key-member"]).Requirement = NeoMemberRequirementKind.Optional;
            var dictionaryType = ThingCollectionType(MemberKind.Dictionary);
            dictionaryType.required = false;
            string saved;
            using (var client = NeoTestSaveStack.ClientFromSchema(data))
            {
                var things = client.save.Get<NeoMemberDictionaryWritable>("ThingsByKey");
                things.SetSerialized("a", NeoValueWritePayload.FromValue(new Dictionary<string, string>()));
                string countId = WriteDeepCount((NeoMemberClassWritable)things["a"]);
                ExecuteSaveAssignment(client, SavePointer("ThingsByKey"), dictionaryType, JValue.CreateNull());
                AssertReleased(client, countId);
                saved = client.SerializeSaveData();
            }
            using var reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            Assert.IsNull(reopened.save.Get<NeoMemberDictionaryWritable>("ThingsByKey").value?.value);
        }

        [Test]
        public void ScriptNullDictionaryEntryReleasesOwnedChildrenBeforeSaveReload()
        {
            var data = BuildHostSlotProjectData();
            var thingType = new ClassTypeInfo { type = MemberKind.Class, classId = "thing-class", required = false };
            string saved;
            using (var client = NeoTestSaveStack.ClientFromSchema(data))
            {
                var things = client.save.Get<NeoMemberDictionaryWritable>("ThingsByKey");
                things.SetSerialized("a", NeoValueWritePayload.FromValue(new Dictionary<string, string>()));
                string countId = WriteDeepCount((NeoMemberClassWritable)things["a"]);
                ExecuteSaveAssignment(client, PointerKeyOf(SavePointer("ThingsByKey"), "a"), thingType, JValue.CreateNull());
                AssertReleased(client, countId);
                saved = client.SerializeSaveData();
            }
            using var reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            Assert.IsNull(((NeoMemberClassWritable)reopened.save.Get<NeoMemberDictionaryWritable>("ThingsByKey")["a"]).value?.value);
        }

        [Test]
        public void StaticPayloadReplacementReleasesOwnedChildrenBeforeSaveReload()
        {
            var data = BuildHostSlotProjectData();
            data.members["static-thing"] = new ClassMember
            {
                id = "static-thing",
                projectId = "p75-project",
                name = "StaticThing",
                kind = MemberKind.Class,
                DeclaredClassId = "thing-class",
                Storage = NeoMemberStorage.Save,
                Modifier = NeoMemberModifierKind.Static,
                Requirement = NeoMemberRequirementKind.Optional,
            };
            data.classes["save-root-class"].schema["StaticThing"] = "static-thing";
            string saved;
            using (var client = NeoTestSaveStack.ClientFromSchema(data))
            {
                var binding = NeoGeneratedTypesSupport.StaticBinding(client, "static-thing", NeoValueOwnership.Save);
                binding.SetValue(NeoValueWritePayload.FromValue(new Dictionary<string, string>()));
                string countId = WriteDeepCount(binding.GetRequiredNode<NeoMemberClassWritable>());
                binding.SetValue(NeoValueWritePayload.FromValue(new Dictionary<string, string>()));
                AssertReleased(client, countId);
                saved = client.SerializeSaveData();
            }
            using var reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            var reloaded = NeoGeneratedTypesSupport.StaticBinding(reopened, "static-thing", NeoValueOwnership.Save);
            Assert.AreEqual(5d, reloaded.GetRequiredNode<NeoMemberClassWritable>().Get<NeoMemberClassWritable>("Nested")
                .Get<NeoMemberClassWritable>("Deep").Get<NeoMemberIntWritable>("Count").value!.value);
        }

        // A List entry's owned rows are only reachable through the schema's
        // entry member, which a NeoScript TypeInfo doesn't carry.
        [Test]
        public void ScriptNestedListEntryAssignmentReleasesItsEntriesBeforeSaveReload()
        {
            var data = BuildNestedListProjectData();
            string saved;
            using (var client = NeoTestSaveStack.ClientFromSchema(data))
            {
                string countId = WriteNestedListDeepCount(client);
                ExecuteSaveAssignment(client, PointerKeyOf(SavePointer("ThingLists"), "a"),
                    ThingCollectionType(MemberKind.List), new JArray());
                AssertReleased(client, countId);
                saved = client.SerializeSaveData();
            }
            using var reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            Assert.AreEqual(0, ((NeoMemberListWritable)reopened.save.Get<NeoMemberDictionaryWritable>("ThingLists")["a"]).Count);
        }

        [Test]
        public void ScriptNestedListRemovalReleasesItsEntriesBeforeSaveReload()
        {
            var data = BuildNestedListProjectData();
            var listsType = new CollectionTypeInfo
            {
                type = MemberKind.Dictionary,
                required = true,
                entryTypeInfo = ThingCollectionType(MemberKind.List)
            };
            string saved;
            using (var client = NeoTestSaveStack.ClientFromSchema(data))
            {
                string countId = WriteNestedListDeepCount(client);
                ExecuteSaveInstruction(client, new CollectionCallInstruction
                {
                    type = InstructionKind.CollectionCall,
                    mutation = CollectionMutationKind.Remove,
                    target = new WriteTarget { pointer = SavePointer("ThingLists"), typeInfo = listsType, writability = WritabilityKind.Save },
                    args = new Pointer[] { new ValuePointer { type = PointerKind.Value, value = new Value
                        { typeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = true }, value = new JValue("a") } } },
                });
                AssertReleased(client, countId);
                saved = client.SerializeSaveData();
            }
            using var reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            Assert.AreEqual(0, reopened.save.Get<NeoMemberDictionaryWritable>("ThingLists").Count);
        }

        [Test]
        public void ForceUnwrappedSparseNullableListMutationSurvivesReload()
        {
            var data = BuildProjectData();
            data.classes["thing-class"].schema["Maybe"] = "thing-maybe";
            data.members["thing-maybe"] = new ListMember
            {
                id = "thing-maybe",
                projectId = "p75-project",
                name = "Maybe",
                kind = MemberKind.List,
                Requirement = NeoMemberRequirementKind.Optional,
                entryMemberId = "thing-count",
                defaultValue = new ArrayMemberValueBase { value = new[] { "maybe-default" } },
            };
            data.values["maybe-default"] = new NumberMemberValue { id = "maybe-default", value = 1 };
            string saved;
            using (var client = NeoTestSaveStack.ClientFromSchema(data))
            {
                ExecuteSaveInstruction(client, new CollectionCallInstruction
                {
                    type = InstructionKind.CollectionCall,
                    mutation = CollectionMutationKind.Add,
                    target = new WriteTarget
                    {
                        pointer = new ForceUnwrapPointer
                        {
                            type = PointerKind.ForceUnwrap,
                            pointer = PointerKeyOf(SavePointer("Thing"), "Maybe"),
                        },
                        typeInfo = new CollectionTypeInfo { type = MemberKind.List, required = true, entryTypeInfo = new PrimitiveTypeInfo { type = MemberKind.Int, required = true } },
                        writability = WritabilityKind.Save,
                    },
                    args = new Pointer[] { IntLiteral(2) },
                });
                Assert.AreEqual(2, client.save.Get<NeoMemberClassWritable>("Thing").Get<NeoMemberListWritable>("Maybe").Count);
                saved = client.SerializeSaveData();
            }
            using var reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            Assert.AreEqual(2, reopened.save.Get<NeoMemberClassWritable>("Thing").Get<NeoMemberListWritable>("Maybe").Count);
        }

        [Test]
        public void ScriptNestedCollectionClearPreservesSaveOwnership(
            [Values(false, true)] bool unwrap,
            [Values(false, true)] bool localContainer)
        {
            var data = BuildNestedListProjectData();
            string saved;
            using (var client = NeoTestSaveStack.ClientFromSchema(data))
            {
                string countId = WriteNestedListDeepCount(client);
                Pointer pointer = PointerKeyOf(SavePointer("ThingLists"), "a");
                if (localContainer)
                    pointer = new KeyOfPointer
                    {
                        type = PointerKind.KeyOf,
                        keyOf = new KeyOf
                        {
                            pointer = new ListLiteralPointer
                            {
                                type = PointerKind.ListLiteral,
                                typeInfo = new CollectionTypeInfo
                                {
                                    type = MemberKind.List,
                                    required = true,
                                    entryTypeInfo = ThingCollectionType(MemberKind.List),
                                },
                                entries = new[] { pointer },
                            },
                            key = new ValuePointer
                            {
                                type = PointerKind.Value,
                                value = new Value { typeInfo = new PrimitiveTypeInfo { type = MemberKind.Int, required = true }, value = new JValue(0) },
                            },
                        },
                    };
                if (unwrap)
                    pointer = new ForceUnwrapPointer { type = PointerKind.ForceUnwrap, pointer = pointer };
                ExecuteSaveInstruction(client, new CollectionCallInstruction
                {
                    type = InstructionKind.CollectionCall,
                    mutation = CollectionMutationKind.Clear,
                    target = new WriteTarget
                    {
                        pointer = pointer,
                        typeInfo = ThingCollectionType(MemberKind.List),
                        writability = localContainer ? WritabilityKind.Runtime : WritabilityKind.Save,
                    },
                    args = Array.Empty<Pointer>(),
                });
                AssertReleased(client, countId);
                saved = client.SerializeSaveData();
            }
            using var reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            Assert.AreEqual(0, ((NeoMemberListWritable)reopened.save.Get<NeoMemberDictionaryWritable>("ThingLists")["a"]).Count);
        }

        // A generic entry member substitutes through the collection row's stamp.
        [Test]
        public void ScriptGenericNestedListRemovalReleasesItsEntriesBeforeSaveReload()
        {
            var data = BuildNestedListProjectData();
            const string paramT = "save-param-t";
            data.classes["save-root-class"].genericParams = new List<GenericParamDeclaration> { new() { id = paramT, name = "T" } };
            data.members["generic-lists-entry"] = new GenericMember
            {
                id = "generic-lists-entry",
                projectId = "p75-project",
                name = "Things",
                kind = MemberKind.Generic,
                genericParamId = paramT,
            };
            ((DictionaryMember)data.members["thing-lists-member"]).entryMemberId = "generic-lists-entry";
            // P127 §12.1: a dictionary is never a binding node; it stores its closed type.
            data.values["thing-lists"].typeSource = NeoTypeSource.OfType(TestTypeBindings.Dictionary(
                TestTypeBindings.Of(MemberKind.String),
                TestTypeBindings.List(TestTypeBindings.Class("thing-class", required: false))));
            var listsType = new CollectionTypeInfo
            {
                type = MemberKind.Dictionary,
                required = true,
                entryTypeInfo = ThingCollectionType(MemberKind.List)
            };
            string saved;
            using (var client = NeoTestSaveStack.ClientFromSchema(data))
            {
                string countId = WriteNestedListDeepCount(client);
                ExecuteSaveInstruction(client, new CollectionCallInstruction
                {
                    type = InstructionKind.CollectionCall,
                    mutation = CollectionMutationKind.Remove,
                    target = new WriteTarget { pointer = SavePointer("ThingLists"), typeInfo = listsType, writability = WritabilityKind.Save },
                    args = new Pointer[] { new ValuePointer { type = PointerKind.Value, value = new Value
                        { typeInfo = new PrimitiveTypeInfo { type = MemberKind.String, required = true }, value = new JValue("a") } } },
                });
                AssertReleased(client, countId);
                saved = client.SerializeSaveData();
            }
            using var reopened = NeoTestSaveStack.ClientFromSchema(data, loadedSaveContent: saved);
            Assert.AreEqual(0, reopened.save.Get<NeoMemberDictionaryWritable>("ThingLists").Count);
        }

        private static string WriteNestedListDeepCount(NeoClient client)
        {
            var lists = client.save.Get<NeoMemberDictionaryWritable>("ThingLists");
            lists.SetSerialized("a", NeoValueWritePayload.FromValue(Array.Empty<object>()));
            var things = (NeoMemberListWritable)lists["a"];
            things.AddSerialized(NeoValueWritePayload.FromValue(new Dictionary<string, string>()));
            return WriteDeepCount((NeoMemberClassWritable)things[0]);
        }

        /// <summary>Adds a Save <c>Dictionary&lt;string, List&lt;Thing&gt;&gt; ThingLists</c>.</summary>
        private static ProjectData BuildNestedListProjectData()
        {
            ProjectData data = BuildHostSlotProjectData();
            data.classes["save-root-class"].schema["ThingLists"] = "thing-lists-member";
            data.members["thing-list-entry"] = new ListMember
            {
                id = "thing-list-entry",
                projectId = "p75-project",
                name = "Things",
                kind = MemberKind.List,
                entryMemberId = "thing-entry",
                Requirement = NeoMemberRequirementKind.Required,
            };
            data.members["thing-lists-member"] = new DictionaryMember
            {
                id = "thing-lists-member",
                projectId = "p75-project",
                name = "ThingLists",
                kind = MemberKind.Dictionary,
                entryMemberId = "thing-list-entry",
                KeyKind = NeoDictionaryKeyKind.String,
                Requirement = NeoMemberRequirementKind.Required,
            };
            ((ObjectMemberValue)data.values["value-save"]).value!["ThingLists"] = "thing-lists";
            data.values["thing-lists"] = ObjectValue("thing-lists", null!);
            return data;
        }

        private static KeyOfPointer SavePointer(string key) => PointerKeyOf(PointerKeyOf(RootPointer(), "Save"), key);

        private static CollectionTypeInfo ThingCollectionType(MemberKind kind) => new()
        {
            type = kind,
            required = true,
            entryTypeInfo = new ClassTypeInfo { type = MemberKind.Class, classId = "thing-class", required = false },
        };

        private static void ExecuteSaveAssignment(NeoClient client, Pointer target, TypeInfo typeInfo, JToken value) =>
            ExecuteSaveInstruction(client, new AssignInstruction
            {
                type = InstructionKind.Assign,
                operatorValue = "=",
                target = new WriteTarget { pointer = target, typeInfo = typeInfo, writability = WritabilityKind.Save },
                pointer = new ValuePointer { type = PointerKind.Value, value = new Value { typeInfo = typeInfo, value = value } },
            });

        private static void ExecuteSaveInstruction(NeoClient client, Instruction instruction)
        {
            var ctx = new NSGetterEvaluator.Context(client, null, null);
            var root = NeoScriptRuntimeRoot(client, ctx);
            ctx = ctx.WithRoot(root);
            NeoScriptExecutor.Execute(client, new FunctionWithReturnType
            {
                compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                parameters = Array.Empty<Variable>(),
                typeInfo = new PrimitiveTypeInfo { type = MemberKind.Null, required = true },
                instructions = new[] { instruction },
            }, new Dictionary<string, object?> { ["__root__"] = root }, ctx);
        }

        private static string WriteDeepCount(NeoMemberClassWritable thing)
        {
            var count = thing.Get<NeoMemberClassWritable>("Nested")
                .Get<NeoMemberClassWritable>("Deep")
                .Get<NeoMemberIntWritable>("Count");
            count.Set(42);
            return count.value!.id;
        }

        private static void AssertReleased(NeoClient client, string countId)
        {
            Assert.IsFalse(client.saveValues.ContainsKey(countId), "The replaced instance's owned rows are released.");
            CollectionAssert.IsEmpty(client.FindUnlinkedSaveValueIds());
        }

        /// <summary>Nested things in a class slot, an ordered List and a Dictionary on Save.</summary>
        private static ProjectData BuildHostSlotProjectData()
        {
            ProjectData data = BuildNestedProjectData();
            var saveRoot = data.classes["save-root-class"];
            saveRoot.schema["Things"] = "things-member";
            saveRoot.schema["ThingsByKey"] = "things-by-key-member";
            data.members["thing-entry"] = new ClassMember
            {
                id = "thing-entry",
                projectId = "p75-project",
                name = "Thing",
                kind = MemberKind.Class,
                DeclaredClassId = "thing-class",
                Requirement = NeoMemberRequirementKind.Optional,
            };
            data.members["things-member"] = new ListMember
            {
                id = "things-member",
                projectId = "p75-project",
                name = "Things",
                kind = MemberKind.List,
                entryMemberId = "thing-entry",
                Requirement = NeoMemberRequirementKind.Required,
            };
            data.members["things-by-key-member"] = new DictionaryMember
            {
                id = "things-by-key-member",
                projectId = "p75-project",
                name = "ThingsByKey",
                kind = MemberKind.Dictionary,
                entryMemberId = "thing-entry",
                KeyKind = NeoDictionaryKeyKind.String,
                Requirement = NeoMemberRequirementKind.Required,
            };
            var saveValue = (ObjectMemberValue)data.values["value-save"];
            saveValue.value!["Things"] = "things-list";
            saveValue.value["ThingsByKey"] = "things-by-key";
            data.values["things-list"] = new ArrayMemberValue { id = "things-list", value = Array.Empty<string>() };
            data.values["things-by-key"] = ObjectValue("things-by-key", null!);
            return data;
        }

        [Test]
        public void GarbageCollectorKeepsOverridesWrittenUnderASparseSpine()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(
                BuildNestedProjectData());
            NeoMemberIntWritable count = client.save
                .Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberClassWritable>("Nested")
                .Get<NeoMemberClassWritable>("Deep")
                .Get<NeoMemberIntWritable>("Count");

            count.Set(42);
            string virtualId = count.value!.id;
            Assert.IsTrue(client.saveValues.ContainsKey(virtualId));

            // The spine is sparse by design: no ancestor body links this id,
            // so only the virtual index can prove it reachable.
            CollectionAssert.IsEmpty(client.FindUnlinkedSaveValueIds());
            Assert.AreEqual(0, client.RunGarbageCollector());

            Assert.IsTrue(client.saveValues.ContainsKey(virtualId));
            Assert.AreEqual(
                42d,
                client.save
                    .Get<NeoMemberClassWritable>("Thing")
                    .Get<NeoMemberClassWritable>("Nested")
                    .Get<NeoMemberClassWritable>("Deep")
                    .Get<NeoMemberIntWritable>("Count")
                    .value!.value);
        }

        [Test]
        public void GarbageCollectorKeepsOverrideWrittenUnderVirtualOrderedList()
        {
            ProjectData data = BuildUnorderedListProjectData("thing-item-a");
            ((ListMember)data.members["thing-items"]).ListKind =
                NeoListKind.Ordered;
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            NeoMemberList items = client.save
                .Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberList>("Items");
            var entry = (NeoMemberStringWritable)items.Single();
            string listId = items.value!.id;
            string entryId = entry.value!.id;

            entry.Set("Saved override");

            Assert.IsFalse(client.saveValues.ContainsKey(listId),
                "writing an omitted child keeps its virtual container sparse");
            Assert.IsTrue(client.saveValues.ContainsKey(entryId));
            CollectionAssert.IsEmpty(client.FindUnlinkedSaveValueIds());
            Assert.AreEqual(0, client.RunGarbageCollector());
            Assert.AreEqual(
                "Saved override",
                ((StringMemberValue)client.saveValues[entryId]).value);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LocalSparseWriteDoesNotNotifyUnchangedVirtualSiblings(bool includeUnchangedParent)
        {
            ProjectData data = BuildProjectData();
            data.classes["thing-class"].schema["Sibling"] = "thing-sibling";
            data.members["thing-sibling"] = new IntMember
            {
                id = "thing-sibling",
                projectId = "p75-project",
                name = "Sibling",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new NumberMemberValueBase { value = 8 },
            };
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);
            var thing = client.save.Get<NeoMemberClassWritable>("Thing");
            var count = thing.Get<NeoMemberIntWritable>("Count");
            var sibling = thing.Get<NeoMemberIntWritable>("Sibling");
            string siblingId = sibling.value!.id;
            Assert.IsTrue(client.TryGetValue<NumberMemberValue>(siblingId, out var cachedSibling));
            var notified = new HashSet<string>();
            client.OnWritableValueChanged += (_, id) => notified.Add(id);

            if (includeUnchangedParent)
            {
                var parent = JObject.FromObject(thing.value!).ToObject<ObjectMemberValue>()!;
                client.SetWritableValues(NeoValueOwnership.Save, new MemberValue[]
                {
                    parent,
                    new NumberMemberValue { id = count.value!.id, value = 42 },
                });
            }
            else
                count.Set(42);

            Assert.AreEqual(42, count.value!.value);
            Assert.AreEqual(8, sibling.value!.value);
            Assert.IsFalse(sibling.isDisposed);
            Assert.IsTrue(client.TryGetValue<NumberMemberValue>(siblingId, out var retainedSibling));
            Assert.AreSame(cachedSibling, retainedSibling, "An ordinary overlay must reuse the cached sibling default.");
            Assert.That(notified, Does.Contain(count.value.id));
            Assert.That(notified, Does.Not.Contain(siblingId));
        }

        [Test]
        public void LiveApplyRejectsMalformedReplayBeforeChangingRowsOrHeldWrappers()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(
                BuildTwoRootProjectData());
            Assert.AreEqual(
                5d,
                client.save
                    .Get<NeoMemberClassWritable>("Thing")
                    .Get<NeoMemberIntWritable>("Count")
                    .value!.value);

            NeoMemberIntWritable heldCount = client.save.Get<NeoMemberClassWritable>("Thing").Get<NeoMemberIntWritable>("Count");
            string beforeSave = client.SerializeSaveData();
            string beforeSession = Newtonsoft.Json.JsonConvert.SerializeObject(client.sessionValues);
            int changed = 0;
            client.OnWritableValueChanged += (_, __) => changed++;
            JObject incoming = JObject.Parse(beforeSave);
            var values = (JObject)incoming["values"]!;
            values[heldCount.value!.id] = JObject.FromObject(new NumberMemberValue
            {
                id = heldCount.value.id,
                value = 42
            });
            // The first root has a valid edit; the second recipe is invalid.
            // Neither root may change when the complete batch is rejected.
            values["other-instance"] = JObject.Parse(@"{
  'id':'other-instance',
  'classId':'thing-class',
  'value':{},
  'constructorArgs':{},
  'instanceConstructorId':'missing-ctor',
  'createdAt':'2026-08-22T00:00:00.000Z',
  'updatedAt':'2026-08-22T00:00:00.000Z'
}".Replace('\'', '"'));

            Assert.Throws<InvalidOperationException>(() => client.ApplyExternalSaveContent(incoming.ToString()));
            Assert.AreEqual(beforeSave, client.SerializeSaveData());
            Assert.AreEqual(beforeSession, Newtonsoft.Json.JsonConvert.SerializeObject(client.sessionValues));
            Assert.AreEqual(0, changed);
            Assert.IsFalse(heldCount.isDisposed);
            Assert.AreEqual(5d, heldCount.value!.value);

            Assert.AreEqual(
                5d,
                client.save
                    .Get<NeoMemberClassWritable>("Thing")
                    .Get<NeoMemberIntWritable>("Count")
                    .value!.value,
                "A malformed root must not cost every other root its virtual values.");
        }

        [Test]
        public void ExternalFieldPatchKeepsWrappersBoundToTheMaterializedGraph()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(
                BuildNestedProjectData());
            NeoMemberClassWritable thing = client.save
                .Get<NeoMemberClassWritable>("Thing");
            NeoMemberIntWritable held = thing
                .Get<NeoMemberClassWritable>("Nested")
                .Get<NeoMemberClassWritable>("Deep")
                .Get<NeoMemberIntWritable>("Count");
            Assert.AreEqual(5d, held.value!.value);
            string countId = held.value.id;

            JObject incoming = JObject.Parse(client.SerializeSaveData());
            ((JObject)incoming["values"]!)[countId] = JObject.FromObject(
                new NumberMemberValue { id = countId, value = 73 });

            int constructions = client.VirtualConstructionCount;
            client.ApplyExternalSaveContent(incoming.ToString());

            // P130: a field patch re-shadows its slot. Nothing is rebuilt, so
            // the held wrapper stays bound and serves the incoming value.
            Assert.AreEqual(constructions, client.VirtualConstructionCount);
            Assert.IsFalse(held.isDisposed);
            Assert.AreEqual(73d, held.value!.value);
            Assert.AreEqual(
                73d,
                thing
                    .Get<NeoMemberClassWritable>("Nested")
                    .Get<NeoMemberClassWritable>("Deep")
                    .Get<NeoMemberIntWritable>("Count")
                    .value!.value);
        }

        // -------------------------------------------------------------------
        // Three-way id parity. Every literal below is uuidv5 (RFC 4122,
        // SHA-1, big-endian) of "{bareRootId}:{sourceIdentity}" under the P75
        // namespace 3e8ca0b3-e3f1-5d5f-bf2f-6ab5ee3896d0, so the TypeScript
        // suite can assert the same strings from the same two inputs.
        // -------------------------------------------------------------------

        [Test]
        public void UnorderedListEntryIdsFollowTheDeclaredDefaultOrder()
        {
            // The parity risk: C# indexes unordered entries in wrapper
            // enumeration order and TypeScript in resolver visit order. A
            // replayed entry carries no authored-child provenance, so the id
            // falls back to the POSITIONAL identity and the two runtimes agree
            // only while both walk the declared default in its own order. The
            // literals below pin that walk; the entry VALUE ids the fixture
            // declares deliberately do not appear in them.
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(
                BuildUnorderedListProjectData("entry-a", "entry-b", "entry-c"));
            NeoMemberList items = client.save
                .Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberList>("Items");

            string[] entryIds = items
                .Select(item => item.value!.id)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToArray();

            CollectionAssert.AreEqual(
                new[]
                {
                    // path:thing-item:$/{class Items}/{list 1}
                    "3e2e712d-a6f4-596c-9add-a0f2457f78c0",
                    // path:thing-item:$/{class Items}/{list 2}
                    "4b374fc6-bee8-5552-a484-70e70e67c4e5",
                    // path:thing-item:$/{class Items}/{list 0}
                    "631ac656-2e46-555b-8664-420a080fc2a0",
                },
                entryIds);
        }

        [Test]
        public void PositionalSourceIdentitySpellsAnIdLessMemberAsInline()
        {
            var row = new NumberMemberValue { id = "unused" };
            var named = new IntMember
            {
                id = "thing-count",
                name = "Count",
                kind = MemberKind.Int,
            };
            var inline = new IntMember { id = string.Empty, name = "Count", kind = MemberKind.Int };
            const string path = "$/{\"kind\":\"class\",\"schemaKey\":\"Count\"}";

            Assert.AreEqual(
                "path:thing-count:" + path,
                NeoClient.VirtualSourceIdentity(row, named, path));
            Assert.AreEqual(
                "path:<inline>:" + path,
                NeoClient.VirtualSourceIdentity(row, inline, path));
            Assert.AreEqual(
                "35f55577-5ef0-5bf5-861b-070aa19817f5",
                NeoClient.VirtualValueId(
                    "thing-instance",
                    NeoClient.VirtualSourceIdentity(row, named, path)));
            Assert.AreEqual(
                "77712819-a4bd-5105-a9bf-eb4925f94bc3",
                NeoClient.VirtualValueId(
                    "thing-instance",
                    NeoClient.VirtualSourceIdentity(row, inline, path)));
        }

        [Test]
        public void PositionalSourceIdentitySpellsABindingViewAsItsType()
        {
            // A view's id is process-local, so a stored id hashes the type it
            // stands for. The literals are pinned in the web's
            // p127-binding-view-ids.test.ts too (#2540); a tuple's labels
            // don't name its type.
            var row = new NumberMemberValue { id = "unused" };
            TypeBinding Int() => TypeBinding.Closed(new TypeHead(MemberKind.Int, true));
            var list = NeoTypeBindingViews.View(TypeBinding.Closed(
                new TypeHead(MemberKind.List, true),
                new Dictionary<string, TypeBinding> { ["0"] = Int() }));
            TypeBinding pairType = TypeBinding.Closed(
                new TypeHead(MemberKind.Tuple, true, names: new[] { "count", "name" }),
                new Dictionary<string, TypeBinding>
                {
                    ["0"] = Int(),
                    ["1"] = TypeBinding.Closed(new TypeHead(MemberKind.String, true)),
                });
            var pair = NeoTypeBindingViews.View(pairType);
            const string path = "$/{\"kind\":\"class\",\"schemaKey\":\"Value\"}";

            StringAssert.StartsWith(NeoTypeBindingViews.Prefix, list.id);
            string listIdentity = NeoClient.VirtualSourceIdentity(row, list, path);
            Assert.AreEqual(
                "path:view:{\"bindings\":{\"0\":{\"kind\":0,\"type\":{\"required\":true,\"type\":2}}},\"kind\":0,\"type\":{\"required\":true,\"type\":6}}:" + path,
                listIdentity);
            Assert.AreEqual(
                "53d7be86-aa7f-5f6f-8941-34c3cbefd035",
                NeoClient.VirtualValueId("thing-instance", listIdentity));
            Assert.AreEqual(
                "a5cf7189-390f-5c48-8497-e358ec54cedb",
                NeoClient.VirtualValueId("thing-instance", NeoClient.VirtualSourceIdentity(row, pair, path)));
            var dictionary = NeoTypeBindingViews.View(TypeBinding.Closed(
                new TypeHead(MemberKind.Dictionary, true),
                new Dictionary<string, TypeBinding>
                {
                    ["0"] = TypeBinding.Closed(new TypeHead(MemberKind.String, true)),
                    ["1"] = TypeBinding.Closed(new TypeHead(MemberKind.Int, false)),
                }));
            Assert.AreEqual(
                "9e9d0e8d-f25b-5fb4-bc62-b47cf585ef3c",
                NeoClient.VirtualValueId("thing-instance", NeoClient.VirtualSourceIdentity(row, dictionary, path)));
            var box = NeoTypeBindingViews.View(TypeBinding.Closed(
                new TypeHead(MemberKind.Class, false, classId: "box-class"),
                new Dictionary<string, TypeBinding> { ["box-t"] = Int() }));
            Assert.AreEqual(
                "3169e373-dae2-55ab-a7ed-f363531fca75",
                NeoClient.VirtualValueId("thing-instance", NeoClient.VirtualSourceIdentity(row, box, path)));
            var seasons = NeoTypeBindingViews.View(TypeBinding.Closed(
                new TypeHead(MemberKind.Dictionary, true),
                new Dictionary<string, TypeBinding>
                {
                    ["0"] = TypeBinding.Closed(new TypeHead(MemberKind.Enum, true, enumId: "season-enum")),
                    ["1"] = TypeBinding.Closed(
                        new TypeHead(MemberKind.Class, true, classId: "box-class"),
                        new Dictionary<string, TypeBinding> { ["box-t"] = pairType }),
                }));
            Assert.AreEqual(
                "97953885-6ba8-56e3-a8cc-a72678f4c32e",
                NeoClient.VirtualValueId("thing-instance", NeoClient.VirtualSourceIdentity(row, seasons, path)));
        }

        [Test]
        public void PositionalSourceIdentityQuotesTextAsTheWebDoes()
        {
            // JSON.stringify's spelling, whatever the host's serializer
            // settings. Pinned in the web's p127-binding-view-ids.test.ts too (#2540).
            const string text = "boîte\u2028\u2029\ud800\u0001\u007f\"\\🌱";
            var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            Func<Newtonsoft.Json.JsonSerializerSettings>? settings = Newtonsoft.Json.JsonConvert.DefaultSettings;
            Newtonsoft.Json.JsonConvert.DefaultSettings = () => new Newtonsoft.Json.JsonSerializerSettings
            {
                StringEscapeHandling = Newtonsoft.Json.StringEscapeHandling.EscapeNonAscii,
            };
            try
            {
                string path = (string)typeof(NeoClient).GetMethod("AppendVirtualPath", flags)!.Invoke(null,
                    new object[] { "$", "dictionary", "key", text, false })!;
                Assert.AreEqual("$/{\"kind\":\"dictionary\",\"key\":\"boîte\u2028\u2029\\ud800\\u0001\u007f\\\"\\\\🌱\"}", path);
                var view = NeoTypeBindingViews.View(TypeBinding.Closed(
                    new TypeHead(MemberKind.Class, true, classId: text),
                    new Dictionary<string, TypeBinding> { [text] = TypeBinding.Closed(new TypeHead(MemberKind.Int, true)) }));
                Assert.AreEqual(
                    new[] { "d4c3d652-4303-5712-a129-da8aba1013d4", "ed425355-d108-5254-8e88-ba34f238f0a3" },
                    new[]
                    {
                        NeoClient.VirtualValueId("thing-instance", NeoClient.PositionalSourceIdentity("member", path)),
                        NeoClient.VirtualValueId("thing-instance", NeoClient.PositionalSourceIdentity(view.id, path)),
                    });
            }
            finally
            {
                Newtonsoft.Json.JsonConvert.DefaultSettings = settings;
            }
        }

        [Test]
        public void OrderedListEntryIdsArePositional()
        {
            const string listPath = "$/{\"kind\":\"class\",\"schemaKey\":\"Items\"}";
            var expected = new[]
            {
                "631ac656-2e46-555b-8664-420a080fc2a0",
                "3e2e712d-a6f4-596c-9add-a0f2457f78c0",
                "4b374fc6-bee8-5552-a484-70e70e67c4e5",
            };

            for (int index = 0; index < expected.Length; index++)
            {
                Assert.AreEqual(
                    expected[index],
                    NeoClient.VirtualValueId(
                        "thing-instance",
                        $"path:thing-item:{listPath}/{{\"kind\":\"list\",\"index\":{index}}}"),
                    $"Ordered entry {index} must derive from its index, not its identity.");
            }
        }

        [Test]
        public void LiveApplyFieldPatchReachesOnlyItsSlot()
        {
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(
                BuildTwoRootProjectData());
            NeoMemberIntWritable thingCount = client.save
                .Get<NeoMemberClassWritable>("Thing")
                .Get<NeoMemberIntWritable>("Count");
            NeoMemberIntWritable otherCount = client.save
                .Get<NeoMemberClassWritable>("Other")
                .Get<NeoMemberIntWritable>("Count");
            Assert.AreEqual(5d, thingCount.value!.value);
            Assert.AreEqual(5d, otherCount.value!.value);
            string thingCountId = thingCount.value.id;

            JObject incoming = JObject.Parse(client.SerializeSaveData());
            ((JObject)incoming["values"]!)[thingCountId] = JObject.FromObject(
                new NumberMemberValue { id = thingCountId, value = 31 });

            int constructions = client.VirtualConstructionCount;
            client.ApplyExternalSaveContent(incoming.ToString());

            Assert.AreEqual(constructions, client.VirtualConstructionCount, "A field patch rematerializes nothing.");
            Assert.IsFalse(thingCount.isDisposed);
            Assert.AreEqual(31d, thingCount.value!.value);
            Assert.IsFalse(
                otherCount.isDisposed,
                "An untouched root must not be re-expanded by a patch that never reached it.");
            Assert.AreEqual(5d, otherCount.value!.value);
            Assert.AreEqual(
                31d,
                client.save
                    .Get<NeoMemberClassWritable>("Thing")
                    .Get<NeoMemberIntWritable>("Count")
                    .value!.value);
        }

        [Test]
        public void LiveApplyRematerializesOnlyARootWhoseConstructorArgumentsChange()
        {
            ProjectData data = BuildLiveConstructorArgumentProjectData();
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data);

            NeoMemberClassWritable thing = client.save
                .Get<NeoMemberClassWritable>("Thing");
            NeoMemberClassWritable other = client.save
                .Get<NeoMemberClassWritable>("Other");
            Assert.AreEqual("from constructor argument", PayloadName(thing));
            Assert.AreEqual("from constructor argument", PayloadName(other));
            NeoMemberClassWritable heldOtherPayload = other
                .Get<NeoMemberClassWritable>("Payload");
            int constructions = client.VirtualConstructionCount;

            // Patching an argument's contents keeps both captures.
            JObject incoming = JObject.Parse(client.SerializeSaveData());
            ReplacePayload(incoming, "constructor-payload", "shared-update");
            client.ApplyExternalSaveContent(incoming.ToString());

            Assert.AreEqual(constructions, client.VirtualConstructionCount);
            Assert.IsFalse(heldOtherPayload.isDisposed);
            Assert.AreEqual("from constructor argument", PayloadName(thing));
            Assert.AreEqual("from constructor argument", PayloadName(other));

            // Changing one root's arguments rematerializes that root only.
            incoming = JObject.Parse(client.SerializeSaveData());
            var retargetedThing = ObjectValue("thing-instance", "thing-class");
            retargetedThing.instanceConstructorId = "thing-ctor";
            retargetedThing.constructorArgs = new Dictionary<string, JToken?>
            {
                ["__arg_0__"] = "alternate-payload",
            };
            retargetedThing.genericBindings = new Dictionary<string, TypeBinding>(
                ((ObjectMemberValue)data.values["thing-instance"]).genericBindings!);
            ((JObject)incoming["values"]!)[retargetedThing.id] =
                JObject.FromObject(retargetedThing);
            client.ApplyExternalSaveContent(incoming.ToString());

            Assert.AreEqual(constructions + 1, client.VirtualConstructionCount);
            Assert.IsFalse(heldOtherPayload.isDisposed);
            Assert.AreEqual("alternate", PayloadName(thing));
            Assert.AreEqual("from constructor argument", PayloadName(other));

            // The new argument's contents are no edge either.
            incoming = JObject.Parse(client.SerializeSaveData());
            ReplacePayload(incoming, "alternate-payload", "updated-alternate");
            client.ApplyExternalSaveContent(incoming.ToString());

            Assert.AreEqual(constructions + 1, client.VirtualConstructionCount);
            Assert.AreEqual("alternate", PayloadName(thing));
        }

        private static ProjectData BuildTwoRootProjectData()
        {
            ProjectData data = BuildProjectData();
            data.classes["save-root-class"].schema["Other"] = "other-member";
            data.members["other-member"] = new ClassMember
            {
                id = "other-member",
                projectId = "p75-project",
                name = "Other",
                kind = MemberKind.Class,
                DeclaredClassId = "thing-class",
                Requirement = NeoMemberRequirementKind.Required,
                Storage = NeoMemberStorage.Save,
            };
            ObjectMemberValue other = ObjectValue("other-instance", "thing-class");
            other.constructorArgs = new Dictionary<string, JToken?>();
            other.instanceConstructorId = null;
            data.values[other.id] = other;
            ((ObjectMemberValue)data.values["value-save"]).value!["Other"] = other.id;
            return data;
        }

        private static ProjectData BuildLiveConstructorArgumentProjectData()
        {
            ProjectData data = BuildGenericConstructorProjectData();
            ConstructorRecord constructor = data.constructors["thing-ctor"];
            data.members["thing-payload"] = new ClassMember
            {
                id = "thing-payload",
                projectId = "p75-project",
                name = "Payload",
                kind = MemberKind.Class,
                DeclaredClassId = "payload-class",
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new ObjectMemberValueBase
                {
                    init = ReturnVariableInitializer(
                        "Payload",
                        ClassType("payload-class"),
                        constructor.action!.parameters,
                        "__arg_0__"),
                },
            };
            data.classes["save-root-class"].schema["Other"] = "other-member";
            data.members["other-member"] = new ClassMember
            {
                id = "other-member",
                projectId = "p75-project",
                name = "Other",
                kind = MemberKind.Class,
                DeclaredClassId = "thing-class",
                Requirement = NeoMemberRequirementKind.Required,
                Storage = NeoMemberStorage.Save,
            };
            var other = ObjectValue("other-instance", "thing-class");
            other.instanceConstructorId = "thing-ctor";
            other.constructorArgs = new Dictionary<string, JToken?>
            {
                ["__arg_0__"] = "constructor-payload",
            };
            other.genericBindings = new Dictionary<string, TypeBinding>(
                ((ObjectMemberValue)data.values["thing-instance"]).genericBindings!);
            data.values[other.id] = other;
            ((ObjectMemberValue)data.values["value-save"]).value!["Other"] =
                other.id;
            data.values["alternate-payload"] = ObjectValue(
                "alternate-payload",
                "payload-class",
                new Dictionary<string, string>
                {
                    ["Name"] = "alternate-payload-name",
                });
            data.values["alternate-payload-name"] = new StringMemberValue
            {
                id = "alternate-payload-name",
                value = "alternate",
            };
            return data;
        }

        private static string? PayloadName(NeoMemberClassWritable root) =>
            root.Get<NeoMemberClassWritable>("Payload")
                .Get<NeoMemberStringWritable>("Name")
                .value!.value;

        private static void ReplacePayload(
            JObject save,
            string payloadId,
            string text)
        {
            string nameId = $"{payloadId}-live-name-{text}";
            var values = (JObject)save["values"]!;
            values[payloadId] = JObject.FromObject(ObjectValue(
                payloadId,
                "payload-class",
                new Dictionary<string, string> { ["Name"] = nameId }));
            values[nameId] = JObject.FromObject(new StringMemberValue
            {
                id = nameId,
                value = text,
            });
        }

        private static ProjectData BuildGenericConstructorProjectData()
        {
            const string paramT = "thing-param-t";
            ProjectData data = BuildProjectData();
            NeoSchemaClass thingClass = data.classes["thing-class"];
            thingClass.schema.Remove("Count");
            thingClass.schema["Payload"] = "thing-payload";
            thingClass.genericParams = new List<GenericParamDeclaration>
            {
                new() { id = paramT, name = "T" },
            };
            thingClass.constructorIds = new[] { "thing-ctor" };
            data.members.Remove("thing-count");
            data.members["thing-payload"] = new GenericMember
            {
                id = "thing-payload",
                projectId = "p75-project",
                name = "Payload",
                kind = MemberKind.Generic,
                genericParamId = paramT,
            };

            NeoSchemaClass payloadClass = SchemaClass(
                "payload-class",
                "Payload",
                NeoMemberStorage.Save);
            payloadClass.schema["Name"] = "payload-name";
            data.classes[payloadClass.id] = payloadClass;
            data.members["payload-name"] = new StringMember
            {
                id = "payload-name",
                projectId = "p75-project",
                name = "Name",
                kind = MemberKind.String,
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new StringMemberValueBase { value = "default" },
            };
            ((GenericMember)data.members["thing-payload"]).defaultValue = new NullMemberValueBase
            {
                classId = payloadClass.id,
                value = new Dictionary<string, string> { ["Name"] = "payload-default-name" },
            };
            data.values["payload-default-name"] = new StringMemberValue
            {
                id = "payload-default-name",
                value = "from generic default",
            };
            data.values["constructor-payload"] = ObjectValue(
                "constructor-payload",
                payloadClass.id,
                new Dictionary<string, string>
                {
                    ["Name"] = "constructor-payload-name",
                });
            data.values["constructor-payload-name"] = new StringMemberValue
            {
                id = "constructor-payload-name",
                value = "from constructor argument",
            };

            var placement = (ClassMember)data.members["thing-member"];
            placement.classArguments = new Dictionary<string, TypeBinding>
            {
                [paramT] = TestTypeBindings.Of(MemberKind.String),
            };
            var root = (ObjectMemberValue)data.values["thing-instance"];
            root.genericBindings = TestTypeBindings.Stamp((paramT, TestTypeBindings.Class(payloadClass.id)));
            root.instanceConstructorId = "thing-ctor";
            root.constructorArgs = new Dictionary<string, JToken?>
            {
                ["__arg_0__"] = JToken.FromObject("constructor-payload"),
            };
            var genericArgument = new FunctionArgumentTypeInfo
            {
                name = "Payload",
                type = MemberKind.Generic,
                required = true,
                ownerClassId = thingClass.id,
                genericParamId = paramT,
            };
            data.constructors["thing-ctor"] = new ConstructorRecord
            {
                id = "thing-ctor",
                projectId = "p75-project",
                classId = thingClass.id,
                argumentTypes = new[] { genericArgument },
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[]
                    {
                        new Variable
                        {
                            id = "__this__",
                            typeInfo = new ClassTypeInfo
                            {
                                type = MemberKind.Class,
                                required = true,
                                classId = thingClass.id,
                            },
                        },
                        new Variable
                        {
                            id = "__root__",
                            typeInfo = new ClassTypeInfo
                            {
                                type = MemberKind.Class,
                                required = true,
                                classId = "save-root-class",
                            },
                        },
                        new Variable
                        {
                            id = "__arg_0__",
                            typeInfo = genericArgument,
                        },
                    },
                    typeInfo = new PrimitiveTypeInfo
                    {
                        type = MemberKind.Null,
                        required = true,
                    },
                    instructions = Array.Empty<Instruction>(),
                },
            };

            return data;
        }

        private static ProjectData BuildProjectData(double defaultCount = 5)
        {
            const string projectId = "p75-project";
            var assetsRootClass = SchemaClass("assets-root-class", "AssetsRoot", NeoMemberStorage.Immutable);
            var saveRootClass = SchemaClass("save-root-class", "SaveRoot", NeoMemberStorage.Save);
            var sessionRootClass = SchemaClass("session-root-class", "SessionRoot", NeoMemberStorage.Session);
            var thingClass = SchemaClass("thing-class", "Thing", NeoMemberStorage.Save);

            saveRootClass.schema["Thing"] = "thing-member";
            thingClass.schema["Count"] = "thing-count";

            var assetsRoot = RootMember(
                projectId,
                "assets-root",
                "Assets",
                assetsRootClass.id,
                NeoMemberStorage.Immutable,
                "value-assets");
            var saveRoot = RootMember(
                projectId,
                "save-root",
                "Save",
                saveRootClass.id,
                NeoMemberStorage.Save,
                "value-save");
            var sessionRoot = RootMember(
                projectId,
                "session-root",
                "Session",
                sessionRootClass.id,
                NeoMemberStorage.Session,
                "value-session");
            var thingMember = new ClassMember
            {
                id = "thing-member",
                projectId = projectId,
                name = "Thing",
                kind = MemberKind.Class,
                DeclaredClassId = thingClass.id,
                Requirement = NeoMemberRequirementKind.Required,
                Storage = NeoMemberStorage.Save,
            };
            var countMember = new IntMember
            {
                id = "thing-count",
                projectId = projectId,
                name = "Count",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new NumberMemberValueBase { value = defaultCount },
            };
            var thing = ObjectValue("thing-instance", thingClass.id);
            thing.constructorArgs = new Dictionary<string, JToken?>();
            thing.instanceConstructorId = null;

            return new ProjectData
            {
                project = new Project
                {
                    id = projectId,
                    name = "P75",
                    rootAssetsMemberId = assetsRoot.id,
                    rootSaveFileMemberId = saveRoot.id,
                    rootSessionMemberId = sessionRoot.id,
                },
                members = new Dictionary<string, JsonMember>
                {
                    [assetsRoot.id] = assetsRoot,
                    [saveRoot.id] = saveRoot,
                    [sessionRoot.id] = sessionRoot,
                    [thingMember.id] = thingMember,
                    [countMember.id] = countMember,
                },
                values = new Dictionary<string, MemberValue>
                {
                    ["value-assets"] = ObjectValue("value-assets", assetsRootClass.id),
                    ["value-save"] = ObjectValue(
                        "value-save",
                        saveRootClass.id,
                        new Dictionary<string, string> { ["Thing"] = thing.id }),
                    ["value-session"] = ObjectValue("value-session", sessionRootClass.id),
                    [thing.id] = thing,
                },
                classes = new Dictionary<string, NeoSchemaClass>
                {
                    [assetsRootClass.id] = assetsRootClass,
                    [saveRootClass.id] = saveRootClass,
                    [sessionRootClass.id] = sessionRootClass,
                    [thingClass.id] = thingClass,
                },
                enums = new Dictionary<string, NeoCompose.Runtime.Json.Enum>(),
            }.WithUserRoot();
        }

        private static ProjectData BuildUnorderedListProjectData(
            params string[] entryValueIds)
        {
            if (entryValueIds.Length == 0)
                entryValueIds = new[] { "thing-item-a", "thing-item-b" };
            ProjectData data = BuildProjectData();
            data.classes["thing-class"].schema.Remove("Count");
            data.classes["thing-class"].schema["Items"] = "thing-items";
            data.members.Remove("thing-count");
            data.members["thing-item"] = new StringMember
            {
                id = "thing-item",
                projectId = "p75-project",
                name = "Item",
                kind = MemberKind.String,
                Requirement = NeoMemberRequirementKind.Required,
            };
            data.members["thing-items"] = new ListMember
            {
                id = "thing-items",
                projectId = "p75-project",
                name = "Items",
                kind = MemberKind.List,
                Requirement = NeoMemberRequirementKind.Required,
                ListKind = NeoListKind.Unordered,
                entryMemberId = "thing-item",
                defaultValue = new ArrayMemberValueBase { value = entryValueIds },
            };
            for (int index = 0; index < entryValueIds.Length; index++)
            {
                data.values[entryValueIds[index]] = new StringMemberValue
                {
                    id = entryValueIds[index],
                    value = ((char)('A' + index)).ToString(),
                };
            }
            return data;
        }

        /// <summary>
        /// <c>Thing.Reward</c> is typed <c>IReward</c> and defaults to a
        /// <c>CoinReward</c> (Amount 5). <c>GemReward</c> has Amount 50 and
        /// Carats 3.
        /// </summary>
        private static ProjectData BuildInterfaceRewardProjectData()
        {
            ProjectData data = BuildProjectData();
            data.classes["thing-class"].schema.Remove("Count");
            data.classes["thing-class"].schema["Reward"] = "thing-reward";
            data.members.Remove("thing-count");
            data.interfaces = new Dictionary<string, Interface>
            {
                ["reward-interface"] = new()
                {
                    id = "reward-interface",
                    projectId = "p75-project",
                    name = "IReward",
                    members = new Dictionary<string, InterfaceMember>(),
                },
            };
            var reward = (ClassMember)JToken.Parse(
                "{'id':'thing-reward','projectId':'p75-project','name':'Reward','kind':7,"
                    + "'interfaceId':'reward-interface','createdAt':'x','updatedAt':'x',"
                    + "'defaultValue':{'classId':'coin-class','value':{}}}").ToObject<JsonMember>()!;
            reward.Requirement = NeoMemberRequirementKind.Required;
            data.members[reward.id] = reward;

            void AddReward(string classId, string name, params (string Field, double Value)[] fields)
            {
                NeoSchemaClass rewardClass = SchemaClass(classId, name, NeoMemberStorage.Save);
                rewardClass.implementsInterfaces = new List<InterfaceConstruction> { new() { interfaceId = "reward-interface" } };
                foreach (var (field, value) in fields)
                {
                    string memberId = $"{classId}-{field}";
                    rewardClass.schema[field] = memberId;
                    data.members[memberId] = new IntMember
                    {
                        id = memberId,
                        projectId = "p75-project",
                        name = field,
                        kind = MemberKind.Int,
                        Requirement = NeoMemberRequirementKind.Required,
                        defaultValue = new NumberMemberValueBase { value = value },
                    };
                }
                data.classes[classId] = rewardClass;
            }

            AddReward("coin-class", "CoinReward", ("Amount", 5));
            AddReward("gem-class", "GemReward", ("Amount", 50), ("Carats", 3));
            return data;
        }

        private static ProjectData BuildNestedProjectData()
        {
            ProjectData data = BuildProjectData();
            data.classes["thing-class"].schema.Remove("Count");
            data.classes["thing-class"].schema["Nested"] = "thing-nested";
            data.members.Remove("thing-count");
            data.members["thing-nested"] = new ClassMember
            {
                id = "thing-nested",
                projectId = "p75-project",
                name = "Nested",
                kind = MemberKind.Class,
                DeclaredClassId = "nested-class",
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new ObjectMemberValueBase { value = new Dictionary<string, string>() },
            };
            data.members["nested-deep"] = new ClassMember
            {
                id = "nested-deep",
                projectId = "p75-project",
                name = "Deep",
                kind = MemberKind.Class,
                DeclaredClassId = "deep-class",
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new ObjectMemberValueBase { value = new Dictionary<string, string>() },
            };
            data.members["deep-count"] = new IntMember
            {
                id = "deep-count",
                projectId = "p75-project",
                name = "Count",
                kind = MemberKind.Int,
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new NumberMemberValueBase { value = 5 },
            };
            data.classes["nested-class"] = SchemaClass(
                "nested-class",
                "Nested",
                NeoMemberStorage.Save);
            data.classes["nested-class"].schema["Deep"] = "nested-deep";
            data.classes["deep-class"] = SchemaClass(
                "deep-class",
                "Deep",
                NeoMemberStorage.Save);
            data.classes["deep-class"].schema["Count"] = "deep-count";
            return data;
        }

        private static ProjectData BuildNestedAggregateConstructorProjectData()
        {
            ProjectData data = BuildNestedProjectData();
            var deepType = new ClassTypeInfo
            {
                type = MemberKind.Class,
                required = true,
                classId = "deep-class",
            };
            var deepArgument = new FunctionArgumentTypeInfo
            {
                name = "InitialDeep",
                type = MemberKind.Class,
                required = true,
                classId = "deep-class",
            };
            var externalDeepArgument = new FunctionArgumentTypeInfo
            {
                name = "ExternalDeep",
                type = MemberKind.Class,
                required = true,
                classId = "deep-class",
            };
            var literalArgument = new FunctionArgumentTypeInfo
            {
                name = "Literal",
                type = MemberKind.String,
                required = true,
            };
            var stringType = new PrimitiveTypeInfo
            {
                type = MemberKind.String,
                required = true,
            };
            var stringListType = new CollectionTypeInfo
            {
                type = MemberKind.List,
                required = true,
                entryTypeInfo = stringType,
            };
            var itemsArgument = new FunctionArgumentTypeInfo
            {
                name = "InitialItems",
                type = MemberKind.List,
                required = true,
                entryTypeInfo = stringType,
            };
            var labelsArgument = new FunctionArgumentTypeInfo
            {
                name = "InitialLabels",
                type = MemberKind.Dictionary,
                required = true,
                entryTypeInfo = stringListType,
            };
            Variable[] constructorParameters =
            {
                ConstructorVariable("__this__", ClassType("nested-class")),
                ConstructorVariable("__root__", ClassType("save-root-class")),
                ConstructorVariable("__arg_0__", deepArgument),
                ConstructorVariable("__arg_1__", externalDeepArgument),
                ConstructorVariable("__arg_2__", literalArgument),
                ConstructorVariable("__arg_3__", itemsArgument),
                ConstructorVariable("__arg_4__", labelsArgument),
            };
            data.classes["nested-class"].constructorIds =
                new[] { "nested-ctor" };
            data.constructors["nested-ctor"] = new ConstructorRecord
            {
                id = "nested-ctor",
                projectId = "p75-project",
                classId = "nested-class",
                argumentTypes = new[]
                {
                    deepArgument,
                    externalDeepArgument,
                    literalArgument,
                    itemsArgument,
                    labelsArgument,
                },
                code = string.Empty,
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = constructorParameters,
                    typeInfo = new PrimitiveTypeInfo
                    {
                        type = MemberKind.Null,
                        required = true,
                    },
                    instructions = Array.Empty<Instruction>(),
                },
            };
            ((ClassMember)data.members["nested-deep"]).defaultValue =
                new ObjectMemberValueBase
                {
                    init = ReturnVariableInitializer(
                        "InitialDeep",
                        deepType,
                        constructorParameters,
                        "__arg_0__"),
                };
            data.members["nested-entry"] = new StringMember
            {
                id = "nested-entry",
                projectId = "p75-project",
                name = "Entry",
                kind = MemberKind.String,
                Requirement = NeoMemberRequirementKind.Required,
            };
            data.members["nested-items"] = new ListMember
            {
                id = "nested-items",
                projectId = "p75-project",
                name = "Items",
                kind = MemberKind.List,
                Requirement = NeoMemberRequirementKind.Required,
                ListKind = NeoListKind.Ordered,
                entryMemberId = "nested-entry",
                defaultValue = new ArrayMemberValueBase
                {
                    init = AggregateArgumentInitializer(
                        "InitialItems",
                        MemberKind.List,
                        stringType,
                        constructorParameters,
                        "__arg_3__"),
                },
            };
            data.members["nested-labels"] = new DictionaryMember
            {
                id = "nested-labels",
                projectId = "p75-project",
                name = "Labels",
                kind = MemberKind.Dictionary,
                Requirement = NeoMemberRequirementKind.Required,
                entryMemberId = "nested-label-entry",
                KeyKind = NeoDictionaryKeyKind.String,
                defaultValue = new ObjectMemberValueBase
                {
                    init = AggregateArgumentInitializer(
                        "InitialLabels",
                        MemberKind.Dictionary,
                        stringListType,
                        constructorParameters,
                        "__arg_4__"),
                },
            };
            data.members["nested-label-entry"] = new ListMember
            {
                id = "nested-label-entry",
                projectId = "p75-project",
                name = "Label Entry",
                kind = MemberKind.List,
                Requirement = NeoMemberRequirementKind.Required,
                ListKind = NeoListKind.Ordered,
                entryMemberId = "nested-entry",
            };
            data.classes["nested-class"].schema["Items"] = "nested-items";
            data.classes["nested-class"].schema["Labels"] = "nested-labels";
            data.classes["thing-class"].schema.Remove("Nested");
            data.classes["thing-class"].schema["Holder"] = "thing-holder";
            data.classes["holder-class"] = SchemaClass(
                "holder-class",
                "Holder",
                NeoMemberStorage.Save);
            data.classes["holder-class"].schema["Nested"] = "thing-nested";
            data.members["thing-holder"] = new ClassMember
            {
                id = "thing-holder",
                projectId = "p75-project",
                name = "Holder",
                kind = MemberKind.Class,
                DeclaredClassId = "holder-class",
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new ObjectMemberValueBase
                {
                    classId = "holder-class",
                    value = new Dictionary<string, string>
                    {
                        ["Nested"] = "nested-template",
                    },
                },
            };
            data.values["nested-template"] = new ObjectMemberValue
            {
                id = "nested-template",
                classId = "nested-class",
                value = new Dictionary<string, string>
                {
                    ["Deep"] = "deep-template",
                    ["Items"] = "items-template",
                    ["Labels"] = "labels-template",
                },
                instanceConstructorId = "nested-ctor",
                constructorArgs = new Dictionary<string, JToken?>
                {
                    ["__arg_0__"] = "deep-template",
                    ["__arg_1__"] = "external-deep",
                    ["__arg_2__"] =
                        "12345678-1234-1234-1234-123456789abc",
                    ["__arg_3__"] = "items-template",
                    ["__arg_4__"] = "labels-template",
                },
            };
            data.values["deep-template"] = ObjectValue(
                "deep-template",
                "deep-class");
            data.values["external-deep"] = ObjectValue(
                "external-deep",
                "deep-class");
            data.values["items-template"] = new ArrayMemberValue
            {
                id = "items-template",
                value = new[] { "item-template" },
            };
            data.values["item-template"] = new StringMemberValue
            {
                id = "item-template",
                value = "item value",
            };
            data.values["labels-template"] = new ObjectMemberValue
            {
                id = "labels-template",
                value = new Dictionary<string, string>
                {
                    ["primary"] = "label-template",
                },
            };
            data.values["label-template"] = new ArrayMemberValue
            {
                id = "label-template",
                value = new[] { "label-item-template" },
            };
            data.values["label-item-template"] = new StringMemberValue
            {
                id = "label-item-template",
                value = "label value",
            };
            ((ClassMember)data.members["thing-nested"]).valueId =
                "nested-template";
            return data;
        }

        // Thing.Variants.Other: Initialize is `new Thing()`.
        private static void AddThingVariant(ProjectData data)
        {
            var variantClass = SchemaClass("thing-variant-class", "NeoVariant", NeoMemberStorage.Immutable);
            variantClass.schema["Initialize"] = "thing-variant-initialize";
            data.classes[variantClass.id] = variantClass;
            data.members["thing-variant-initialize"] = new DelegateMember
            {
                id = "thing-variant-initialize",
                projectId = "p75-project",
                name = "Initialize",
                kind = MemberKind.NSDelegate,
                Requirement = NeoMemberRequirementKind.Optional,
                Storage = NeoMemberStorage.Immutable,
                returnTypeInfo = ClassType("thing-class"),
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
            };
            data.values["thing-variant-graph"] = ObjectValue(
                "thing-variant-graph",
                variantClass.id,
                new Dictionary<string, string> { ["Initialize"] = "thing-variant-closure" });
            data.values["thing-variant-closure"] = new DelegateMemberValue
            {
                id = "thing-variant-closure",
                value = new NeoDelegateValue
                {
                    code = "() => new Thing()",
                    action = new FunctionWithReturnType
                    {
                        compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                        parameters = new[]
                        {
                            ConstructorVariable("__this__", ClassType("thing-class")),
                            ConstructorVariable("__root__", ClassType("__root__")),
                        },
                        typeInfo = ClassType("thing-class"),
                        instructions = new Instruction[]
                        {
                            new ReturnInstruction
                            {
                                type = InstructionKind.Return,
                                pointer = new FunctionPointer
                                {
                                    type = PointerKind.Function,
                                    function = new DeclaredConstructorFunction
                                    {
                                        type = FunctionKind.DeclaredConstructor,
                                        info = new DeclaredConstructorInfo
                                        {
                                            schemaClassInfo = ClassType("thing-class"),
                                            constructorId = "thing-ctor",
                                            args = Array.Empty<DeclaredConstructorArgument>(),
                                            fields = Array.Empty<FunctionClassConstructorField>(),
                                        },
                                    },
                                },
                            },
                        },
                    },
                },
            };
            data.variants["thing-variant"] = new VariantRecord
            {
                id = "thing-variant",
                projectId = "p75-project",
                classId = "thing-class",
                name = "Other",
                valueId = "thing-variant-graph",
            };
        }

        /// <summary>
        /// A constructed Save root whose constructor assigns an unordered
        /// list of constructed entries. The entry's Label is init-backed by
        /// its constructor argument, its Name is a plain declaration default,
        /// and its optional Tag has no default, so the first Tag write adds
        /// a key to the entry row and stores the entry itself.
        /// </summary>
        private static ProjectData BuildConstructedUnorderedChildrenProjectData()
        {
            ProjectData data = BuildProjectData();
            var stringType = new PrimitiveTypeInfo
            {
                type = MemberKind.String,
                required = true,
            };
            NeoSchemaClass entryClass = SchemaClass(
                "entry-class",
                "Entry",
                NeoMemberStorage.Save);
            entryClass.schema["Name"] = "entry-name";
            entryClass.schema["Label"] = "entry-label";
            entryClass.schema["Tag"] = "entry-tag";
            entryClass.constructorIds = new[] { "entry-ctor" };
            data.classes[entryClass.id] = entryClass;
            var initialArgument = new FunctionArgumentTypeInfo
            {
                name = "Initial",
                type = MemberKind.String,
                required = true,
            };
            Variable[] entryParameters =
            {
                ConstructorVariable("__this__", ClassType(entryClass.id)),
                ConstructorVariable("__root__", ClassType("__root__")),
                ConstructorVariable("__arg_0__", initialArgument),
            };
            data.constructors["entry-ctor"] = new ConstructorRecord
            {
                id = "entry-ctor",
                projectId = "p75-project",
                classId = entryClass.id,
                argumentTypes = new[] { initialArgument },
                code = string.Empty,
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = entryParameters,
                    typeInfo = new PrimitiveTypeInfo
                    {
                        type = MemberKind.Null,
                        required = true,
                    },
                    instructions = Array.Empty<Instruction>(),
                },
            };
            data.members["entry-name"] = new StringMember
            {
                id = "entry-name",
                projectId = "p75-project",
                name = "Name",
                kind = MemberKind.String,
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new StringMemberValueBase { value = "unnamed" },
            };
            data.members["entry-tag"] = new StringMember
            {
                id = "entry-tag",
                projectId = "p75-project",
                name = "Tag",
                kind = MemberKind.String,
                Requirement = NeoMemberRequirementKind.Optional,
            };
            data.members["entry-label"] = new StringMember
            {
                id = "entry-label",
                projectId = "p75-project",
                name = "Label",
                kind = MemberKind.String,
                Requirement = NeoMemberRequirementKind.Required,
                defaultValue = new StringMemberValueBase
                {
                    init = ReturnVariableInitializer(
                        "Initial",
                        stringType,
                        entryParameters,
                        "__arg_0__"),
                },
            };
            data.members["thing-child"] = new ClassMember
            {
                id = "thing-child",
                projectId = "p75-project",
                name = "Child",
                kind = MemberKind.Class,
                DeclaredClassId = entryClass.id,
                Requirement = NeoMemberRequirementKind.Required,
            };
            data.members["thing-children"] = new ListMember
            {
                id = "thing-children",
                projectId = "p75-project",
                name = "Children",
                kind = MemberKind.List,
                Requirement = NeoMemberRequirementKind.Required,
                ListKind = NeoListKind.Unordered,
                entryMemberId = "thing-child",
                defaultValue = new ArrayMemberValueBase { value = Array.Empty<string>() },
            };
            NeoSchemaClass thingClass = data.classes["thing-class"];
            thingClass.schema.Remove("Count");
            data.members.Remove("thing-count");
            thingClass.schema["Children"] = "thing-children";
            thingClass.constructorIds = new[] { "thing-ctor" };
            var childrenType = new CollectionTypeInfo
            {
                type = MemberKind.List,
                required = true,
                entryTypeInfo = ClassType(entryClass.id),
            };
            data.constructors["thing-ctor"] = new ConstructorRecord
            {
                id = "thing-ctor",
                projectId = "p75-project",
                classId = thingClass.id,
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                code = string.Empty,
                action = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = new[]
                    {
                        ConstructorVariable("__this__", ClassType(thingClass.id)),
                        ConstructorVariable("__root__", ClassType("__root__")),
                    },
                    typeInfo = new PrimitiveTypeInfo
                    {
                        type = MemberKind.Null,
                        required = true,
                    },
                    instructions = new Instruction[]
                    {
                        new AssignInstruction
                        {
                            type = InstructionKind.Assign,
                            operatorValue = "=",
                            target = new WriteTarget
                            {
                                pointer = PointerKeyOf(
                                    new VariablePointer
                                    {
                                        type = PointerKind.Variable,
                                        variableId = "__this__",
                                    },
                                    "Children"),
                                typeInfo = childrenType,
                                writability = WritabilityKind.Session,
                            },
                            pointer = new ListLiteralPointer
                            {
                                type = PointerKind.ListLiteral,
                                typeInfo = childrenType,
                                entries = new Pointer[]
                                {
                                    EntryConstruction(
                                        "call-site",
                                        new FunctionClassConstructorField
                                        {
                                            schemaKey = "Name",
                                            memberId = "entry-name",
                                            valuePointer = StringLiteral("Sprite"),
                                        }),
                                },
                            },
                        },
                    },
                },
            };
            var root = (ObjectMemberValue)data.values["thing-instance"];
            root.instanceConstructorId = "thing-ctor";
            root.constructorArgs = new Dictionary<string, JToken?>();

            // Entry.Variants.Other: Initialize is `new Entry("variant")`, and
            // Overrides set `Label = "overridden"`.
            var variantClass = SchemaClass("entry-variant-class", "NeoVariant", NeoMemberStorage.Immutable);
            variantClass.schema["Initialize"] = "entry-variant-initialize";
            variantClass.schema["Overrides"] = "entry-variant-overrides";
            data.members["entry-variant-overrides"] = new ClassMember
            {
                id = "entry-variant-overrides",
                projectId = "p75-project",
                name = "Overrides",
                kind = MemberKind.Class,
                DeclaredClassId = entryClass.id,
                Payload = NeoMemberPayloadKind.Partial,
                Requirement = NeoMemberRequirementKind.Optional,
                Storage = NeoMemberStorage.Immutable,
            };
            data.values["entry-variant-override"] = ObjectValue(
                "entry-variant-override",
                entryClass.id,
                new Dictionary<string, string> { ["Label"] = "entry-variant-override-label" });
            data.values["entry-variant-override-label"] = new StringMemberValue
            {
                id = "entry-variant-override-label",
                value = "overridden",
            };
            data.classes[variantClass.id] = variantClass;
            data.members["entry-variant-initialize"] = new DelegateMember
            {
                id = "entry-variant-initialize",
                projectId = "p75-project",
                name = "Initialize",
                kind = MemberKind.NSDelegate,
                Requirement = NeoMemberRequirementKind.Optional,
                Storage = NeoMemberStorage.Immutable,
                returnTypeInfo = ClassType(entryClass.id),
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
            };
            data.values["entry-variant-graph"] = ObjectValue(
                "entry-variant-graph",
                variantClass.id,
                new Dictionary<string, string>
                {
                    ["Initialize"] = "entry-variant-closure",
                    ["Overrides"] = "entry-variant-override",
                });
            data.values["entry-variant-closure"] = new DelegateMemberValue
            {
                id = "entry-variant-closure",
                value = new NeoDelegateValue
                {
                    code = "() => new Entry(\"variant\")",
                    action = new FunctionWithReturnType
                    {
                        compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                        parameters = new[]
                        {
                            ConstructorVariable("__this__", ClassType(entryClass.id)),
                            ConstructorVariable("__root__", ClassType("__root__")),
                        },
                        typeInfo = ClassType(entryClass.id),
                        instructions = new Instruction[]
                        {
                            new ReturnInstruction
                            {
                                type = InstructionKind.Return,
                                pointer = EntryConstruction("variant"),
                            },
                        },
                    },
                },
            };
            data.variants["entry-variant"] = new VariantRecord
            {
                id = "entry-variant",
                projectId = "p75-project",
                classId = entryClass.id,
                name = "Other",
                valueId = "entry-variant-graph",
            };
            return data;
        }

        private static FunctionPointer EntryConstruction(
            string initial,
            params FunctionClassConstructorField[] fields) => new()
            {
                type = PointerKind.Function,
                function = new DeclaredConstructorFunction
                {
                    type = FunctionKind.DeclaredConstructor,
                    info = new DeclaredConstructorInfo
                    {
                        schemaClassInfo = ClassType("entry-class"),
                        constructorId = "entry-ctor",
                        args = new[]
                    {
                        new DeclaredConstructorArgument
                        {
                            name = "Initial",
                            valuePointer = StringLiteral(initial),
                        },
                    },
                        fields = fields,
                    },
                },
            };

        private static InitializerBody AggregateArgumentInitializer(
            string code,
            MemberKind kind,
            TypeInfo entryTypeInfo,
            Variable[] parameters,
            string variableId) =>
            ReturnVariableInitializer(
                code,
                new CollectionTypeInfo
                {
                    type = kind,
                    required = true,
                    entryTypeInfo = entryTypeInfo,
                },
                parameters,
                variableId);

        private static InitializerBody ReturnVariableInitializer(
            string code,
            TypeInfo typeInfo,
            Variable[] parameters,
            string variableId) => new()
            {
                code = code,
                compiled = new FunctionWithReturnType
                {
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                    parameters = parameters,
                    typeInfo = typeInfo,
                    instructions = new Instruction[]
                {
                    new ReturnInstruction
                    {
                        type = InstructionKind.Return,
                        pointer = new VariablePointer
                        {
                            type = PointerKind.Variable,
                            variableId = variableId,
                        },
                    },
                },
                },
            };

        private static void AssertAggregateReferenceArguments(
            ObjectMemberValue value,
            string externalArgumentId,
            string uuidLookingLiteral)
        {
            Assert.AreEqual(
                externalArgumentId,
                value.constructorArgs!["__arg_1__"]!.Value<string>(),
                "an aggregate argument that settles no child remains an external durable reference");
            Assert.AreEqual(
                uuidLookingLiteral,
                value.constructorArgs["__arg_2__"]!.Value<string>(),
                "a String argument is data even when it looks like a value id");
        }

        private static ClassTypeInfo ClassType(string classId) => new()
        {
            type = MemberKind.Class,
            required = true,
            classId = classId,
        };

        private static Variable ConstructorVariable(string id, TypeInfo typeInfo) =>
            new()
            {
                id = id,
                typeInfo = typeInfo
            };

        private static NeoSchemaClass SchemaClass(
            string id,
            string name,
            NeoMemberStorage storage)
        {
            return new NeoSchemaClass
            {
                id = id,
                projectId = "p75-project",
                name = name,
                allowedStorage = storage,
                schema = new Dictionary<string, string>(),
            };
        }

        private static ClassMember RootMember(
            string projectId,
            string id,
            string name,
            string classId,
            NeoMemberStorage storage,
            string valueId)
        {
            return new ClassMember
            {
                id = id,
                projectId = projectId,
                name = name,
                kind = MemberKind.Class,
                DeclaredClassId = classId,
                Requirement = NeoMemberRequirementKind.Required,
                Storage = storage,
                valueId = valueId,
            };
        }

        private static Dictionary<string, object?> NeoScriptRuntimeRoot(
            NeoClient client,
            NSGetterEvaluator.Context ctx)
        {
            return new Dictionary<string, object?>
            {
                ["Assets"] = client.assets.value is ObjectMemberValue assets
                    ? NSGetterEvaluator.UnwrapRow(assets, ctx, NeoValueOwnership.Asset)
                    : null,
                ["Save"] = client.save.value is ObjectMemberValue save
                    ? NSGetterEvaluator.UnwrapRow(save, ctx, NeoValueOwnership.Save)
                    : null,
                ["Session"] = client.session.value is ObjectMemberValue session
                    ? NSGetterEvaluator.UnwrapRow(session, ctx, NeoValueOwnership.Session)
                    : null,
            };
        }

        private static PrimitiveTypeInfo IntTypeInfo() => new()
        {
            type = MemberKind.Int,
            required = true,
        };

        private static NumberMemberValueBase ComputedIntInitializer(int value) =>
            new()
            {
                init = new InitializerBody
                {
                    code = value.ToString(),
                    compiled = new FunctionWithReturnType
                    {
                        compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                        parameters = Array.Empty<Variable>(),
                        typeInfo = IntTypeInfo(),
                        instructions = new Instruction[]
                        {
                            new ReturnInstruction
                            {
                                type = InstructionKind.Return,
                                pointer = IntLiteral(value),
                            },
                        },
                    },
                },
            };

        private static ClassMember ClassPlacement(
            string id,
            string name,
            string classId,
            NeoMemberStorage storage,
            NeoMemberRequirementKind requirement = NeoMemberRequirementKind.Required) => new()
            {
                id = id,
                projectId = "p75-project",
                name = name,
                kind = MemberKind.Class,
                DeclaredClassId = classId,
                Storage = storage,
                Requirement = requirement,
            };

        private static FunctionPointer ApplyBaseVariant(Pointer receiver, string classId) => new()
        {
            type = PointerKind.Function,
            function = new VariantApplyFunction
            {
                type = FunctionKind.VariantApply,
                info = new FunctionVariantApplyInfo
                {
                    receiverPointer = receiver,
                    variantPointer = new VariantPointer
                    {
                        type = PointerKind.Variant,
                        classId = classId,
                        variantId = null,
                    },
                    schemaClassInfo = ClassType(classId),
                },
            },
        };

        private static AssignInstruction AssignClass(
            Pointer target,
            Pointer value,
            string classId,
            string writability) => new()
            {
                type = InstructionKind.Assign,
                target = new WriteTarget
                {
                    pointer = target,
                    typeInfo = ClassType(classId),
                    writability = writability,
                },
                operatorValue = "=",
                pointer = value,
            };

        private static FunctionPointer CloneClass(Pointer receiver, string classId) => new()
        {
            type = PointerKind.Function,
            function = new ClassCloneFunction
            {
                type = FunctionKind.ClassClone,
                info = new FunctionClassCloneInfo
                {
                    receiverPointer = receiver,
                    schemaClassInfo = ClassType(classId),
                },
            },
        };

        private static VariablePointer RootPointer() => new()
        {
            type = PointerKind.Variable,
            variableId = "__root__",
        };

        private static ActionTypeInfo ActionTypeInfo() => new()
        {
            type = MemberKind.NSAction,
            required = true,
            argumentTypes = Array.Empty<TypeInfo>(),
        };

        /// <summary>
        /// The pointer form a method group lowers to at a delegate position
        /// (P62 §3.2): a literal member target, never a closure.
        /// </summary>
        private static ValuePointer ListenerPointer(string memberId) => new()
        {
            type = PointerKind.Value,
            value = new Value
            {
                typeInfo = ActionTypeInfo(),
                value = new JObject
                {
                    ["memberId"] = memberId,
                    ["valueId"] = JValue.CreateNull(),
                },
            },
        };

        /// <summary>
        /// <see cref="BuildProjectData"/> plus an NSAction member on Thing
        /// whose declaration default carries one listener — the "constructor
        /// installed a listener set" shape — and two void NSFunctions to
        /// subscribe.
        /// </summary>
        private static ProjectData BuildActionProjectData()
        {
            const string projectId = "p75-project";
            ProjectData data = BuildProjectData();
            data.classes["thing-class"].schema["OnPing"] = "thing-ping";
            data.classes["thing-class"].schema["Early"] = "thing-early";
            data.classes["thing-class"].schema["Late"] = "thing-late";
            var earlyListeners = new NeoActionValue();
            earlyListeners.listeners.Add(new NeoDelegateValue
            {
                memberId = "thing-early",
                valueId = null,
            });
            data.members["thing-ping"] = new ActionMember
            {
                id = "thing-ping",
                projectId = projectId,
                name = "OnPing",
                kind = MemberKind.NSAction,
                // Never nullable: the empty set is the rest state (P62 §2.1).
                Requirement = NeoMemberRequirementKind.Optional,
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                defaultValue = new ActionMemberValueBase { value = earlyListeners },
                createdAt = "x",
                updatedAt = "x",
            };
            data.members["thing-early"] = VoidNSFunction(projectId, "thing-early", "Early");
            data.members["thing-late"] = VoidNSFunction(projectId, "thing-late", "Late");
            return data;
        }

        private static NSFunctionMember VoidNSFunction(
            string projectId,
            string id,
            string name) => new()
            {
                id = id,
                projectId = projectId,
                name = name,
                kind = MemberKind.NSFunction,
                code = "compiled test listener",
                returnTypeInfo = new VoidTypeInfo
                {
                    type = MemberKind.Void,
                    required = true,
                },
                argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                Dispatch = NeoFunctionDispatchKind.Synchronous,
                action = new FunctionWithReturnType
                {
                    parameters = new[]
                {
                    new Variable
                    {
                        id = "__this__",
                        typeInfo = new ClassTypeInfo
                        {
                            type = MemberKind.Class,
                            required = true,
                            classId = "thing-class",
                        },
                    },
                    new Variable
                    {
                        id = "__root__",
                        typeInfo = new ClassTypeInfo
                        {
                            type = MemberKind.Class,
                            required = true,
                            classId = "save-root-class",
                        },
                    },
                },
                    instructions = Array.Empty<Instruction>(),
                    // A void NSFunction's compiled body carries the Null
                    // statement-body result marker, not Void.
                    typeInfo = new PrimitiveTypeInfo
                    {
                        type = MemberKind.Null,
                        required = true,
                    },
                    compilerRevision = FunctionWithReturnType.CurrentCompilerRevision,
                },
                createdAt = "x",
                updatedAt = "x",
            };

        private static ValuePointer StringLiteral(string value) => new()
        {
            type = PointerKind.Value,
            value = new Value
            {
                typeInfo = new PrimitiveTypeInfo
                {
                    type = MemberKind.String,
                    required = true,
                },
                value = JToken.FromObject(value),
            },
        };

        private static ValuePointer IntLiteral(double value) => new()
        {
            type = PointerKind.Value,
            value = new Value
            {
                typeInfo = IntTypeInfo(),
                value = JToken.FromObject(value),
            },
        };

        private static KeyOfPointer PointerKeyOf(Pointer receiver, string key) => new()
        {
            type = PointerKind.KeyOf,
            keyOf = new KeyOf
            {
                pointer = receiver,
                key = new ValuePointer
                {
                    type = PointerKind.Value,
                    value = new Value
                    {
                        typeInfo = new PrimitiveTypeInfo
                        {
                            type = MemberKind.String,
                            required = true,
                        },
                        value = JToken.FromObject(key),
                    },
                },
            },
        };

        private static ObjectMemberValue ObjectValue(
            string id,
            string classId,
            Dictionary<string, string>? value = null)
        {
            return new ObjectMemberValue
            {
                id = id,
                classId = classId,
                value = value ?? new Dictionary<string, string>(),
            };
        }

        [Test]
        public void ConstructorLeafProvenanceMatchesItsSerializedWireShape()
        {
            foreach (object value in new object[]
            {
                new NeoVector2Value { x = -2.25, y = 4 },
                new NeoVector3Value { x = 1, y = 2, z = -3.5 },
                new NeoColorValue { r = 0.25f, g = 0.5f, b = 1, a = 0.75f },
            })
            {
                var token = NeoClient.ConstructorArgumentToken(value, null, "leaf");
                Assert.That(JToken.DeepEquals(token, JToken.FromObject(value)), Is.True);
            }
        }

        /// <summary>
        /// A declaration-default delegate argument — <c>this.SelectSclera</c>
        /// on the row that declares it — records a null <c>valueId</c>.
        /// Recording and replay are the two halves of one round trip, so the
        /// token the first writes must be a token the second accepts.
        /// </summary>
        [Test]
        public void DeclarationDefaultDelegateArgument_RecordsATokenReplayCanRead()
        {
            JToken? token = NeoClient.ConstructorArgumentToken(
                new NeoDelegateValue { memberId = "member-select" },
                null,
                "'selector' of constructor 'constructor-track'");

            Assert.AreEqual(JTokenType.Null, token!["valueId"]!.Type);
            NeoDelegateValue replayed = token.ToObject<NeoDelegateValue>()!;
            Assert.AreEqual("member-select", replayed.memberId);
            Assert.IsNull(replayed.valueId);
        }
    }
}
