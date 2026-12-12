// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Linq;
using NeoCompose.Runtime;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    public sealed class CollectionWriteTests
    {
        [TestCase("EnumAssign", 2)]
        [TestCase("EnumInsert", 1)]
        [TestCase("EnumEntry", 1)]
        [TestCase("LineAssign", 1)]
        [TestCase("LineInsert", 1)]
        [TestCase("LineEntry", 1)]
        [TestCase("MapWrite", 12)]
        [TestCase("MapHeld", 2)]
        [TestCase("ConstructorHelper", 33)]
        [TestCase("CallbackWrite", 2)]
        [TestCase("SetterWrite", 2)]
        [TestCase("TupleWrite", 2)]
        [TestCase("DirectWrite", 1)]
        [TestCase("IndexedOnce", 11)]
        [TestCase("Remove", 0)]
        public void ReadsAfterWrite(string name, int expected)
        {
            var data = NeoTestExport.ReadShared("Packages/com.ryanbliss.neocompose/Tests/collection-write-export.json");
            using var client = NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false);
            var probe = data.classes.Values.Single(type => type.name == "Probe");
            var result = NeoMemberNSFunction.GetOrCreateStatic(client, probe.schema[name]).InvokeStatic();
            Assert.That(result, Is.EqualTo(expected));
        }
    }
}
