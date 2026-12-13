// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using NeoCompose.Runtime;
using NUnit.Framework;
using A = NeoCompose.Tests.AbstractSettableImplementations;

namespace NeoCompose.Tests
{
    /// <summary>
    /// neo-compose #2404: generated C# writes an abstract settable property
    /// through the base type into the override's stored slot or setter body.
    /// </summary>
    public sealed class AbstractSettableImplementationsTests
    {
        private const string Export = "Packages/com.ryanbliss.neocompose/Tests/abstract-settable-implementations-parity-export.json";

        [Test]
        public void BaseTypedWritesReachTheStoredField()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(NeoTestExport.ReadShared(Export), assumeCurrentSchema: false);
            using var project = new A.TestProjectNeo(client);
            A.Base value = new A.Stored();

            value.Count = 5;
            value.Pet = new A.Animal(Legs: 2);

            Assert.That(value.Count, Is.EqualTo(5));
            Assert.That(value.Pet.Legs, Is.EqualTo(2));
            Assert.That(((A.Stored)value).Count, Is.EqualTo(5));
        }

        [Test]
        public void BaseTypedWritesRunTheBodiedSetter()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(NeoTestExport.ReadShared(Export), assumeCurrentSchema: false);
            using var project = new A.TestProjectNeo(client);
            A.Base value = new A.Bodied();

            value.Count = 4;

            Assert.That(value.Count, Is.EqualTo(8));
        }

        // neo-compose #3223: an auto-property override keeps its initializer.
        [Test]
        public void BaseTypedWritesReachTheAutoProperty()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(NeoTestExport.ReadShared(Export), assumeCurrentSchema: false);
            using var project = new A.TestProjectNeo(client);
            A.Base value = new A.Auto();

            Assert.That(value.Count, Is.EqualTo(6));
            value.Count += 3;

            Assert.That(((A.Auto)value).Count, Is.EqualTo(9));
        }

        // neo-compose #3233: an abstract re-declaration leaves the interface's setter to its subclass.
        [Test]
        public void InterfaceTypedWritesRunTheSubclassSetter()
        {
            using var client = NeoTestSaveStack.ClientFromSchema(NeoTestExport.ReadShared(Export), assumeCurrentSchema: false);
            using var project = new A.TestProjectNeo(client);
            A.ICounted value = new A.Tally();

            value.Count = 5;

            Assert.That(value.Count, Is.EqualTo(6));
        }
    }
}
