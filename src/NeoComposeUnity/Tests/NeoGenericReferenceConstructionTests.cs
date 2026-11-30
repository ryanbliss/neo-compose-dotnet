// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    /// <summary>Actual compiler export: generic stored references retain their ownership distinction.</summary>
    public class NeoGenericReferenceConstructionTests
    {
        // This export's source is owned-collection-collection-source.json's
        // at an earlier revision. Its returns and refusals run against the
        // current export in NeoOwnedCollectionInsertionTests.

        [Test]
        public void ScalarIdsRemainLiteralAcrossCalls()
        {
            using NeoClient client = Client();
            Assert.AreEqual(1, InvokeProbe(client, "SaveScalarIds"));
            Assert.AreEqual(2, InvokeProbe(client, "ReadScalarIds"));
        }

        // A construction's reference type arguments are bindings (P127
        // §12.1), so retargeting the export's leftover Lookup members
        // changes nothing it builds.
        [TestCase("ListReferences", 7)]
        [TestCase("DictionaryReferences", 7)]
        [TestCase("TupleReferences", 8)]
        public void ConstructionsIgnoreLookupDescriptorMembers(string probe, int expected)
        {
            ProjectData data = Data();
            string differentTarget = data.classes.Values.Single(type => type.name == "Deep").id;
            foreach (LookupMember lookup in data.members.Values.OfType<LookupMember>())
            {
                if (lookup.declaredTypeInfo is ClassTypeInfo target)
                    target.classId = differentTarget;
            }
            using NeoClient client = NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false);
            Assert.AreEqual(expected, InvokeProbe(client, probe));
        }

        [Test]
        public void ReadProjectionStillElidesHandleReferencesWhileStoredProjectionDoesNot()
        {
            using NeoClient client = Client();
            Member descriptor = client.members.Values.OfType<ListMember>().Single(list =>
                client.members[list.entryMemberId] is LookupMember lookup && lookup.declaredTypeInfo is ClassTypeInfo);
            var read = (CollectionTypeInfo)NeoNSFunctionRuntime.TypeInfoFromBindingMember(
                client, descriptor, NeoGenericResolution.EmptyEnv, new HashSet<string>());
            var stored = (CollectionTypeInfo)NeoNSFunctionRuntime.TypeInfoFromBindingMember(
                client, descriptor, NeoGenericResolution.EmptyEnv, new HashSet<string>(),
                NeoNSFunctionRuntime.BindingTypeProjection.Stored);
            Assert.AreEqual(MemberKind.Class, read.entryTypeInfo.type);
            Assert.AreEqual(MemberKind.Reference, stored.entryTypeInfo.type);
            Assert.IsFalse(NeoClient.TypeInfoMatches(read, stored));
            Assert.IsTrue(NeoClient.TypeInfoMatches(read.entryTypeInfo, ((ReferenceTypeInfo)stored.entryTypeInfo).targetTypeInfo));
        }

        private static ProjectData Data()
        {
            return NeoTestExport.Read(File.ReadAllText(
                "Packages/com.ryanbliss.neocompose/Tests/generic-reference-construction-export.json"));
        }

        private static NeoClient Client()
        {
            return NeoTestSaveStack.ClientFromSchema(Data(), assumeCurrentSchema: false);
        }

        private static object? InvokeProbe(NeoClient client, string name)
        {
            Member function = client.members.Values.Single(member => member is NSFunctionMember && member.name == name);
            return NeoMemberNSFunction.GetOrCreateStatic(client, function.id).InvokeStatic(Array.Empty<object?>());
        }
    }
}
