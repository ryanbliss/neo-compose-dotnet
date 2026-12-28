// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using NeoCompose.Runtime;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    /// <summary>
    /// ryanbliss/neo-compose#3455 and #800. Property, constant and comparison
    /// patterns, and the bindings of <c>is</c> and switch arms, return what
    /// the CLI source fixture pins.
    /// </summary>
    public class PropertyPatternsParityTests
    {
        private const string PackageRoot = "Packages/com.ryanbliss.neocompose/Tests";
        private static readonly string ExportPath = Path.Combine(PackageRoot, "property-patterns-parity-export.json");
        private static readonly string LocalePath = Path.Combine(PackageRoot, "property-patterns-parity-export.locale.json");

        public static IEnumerable<string> Returns()
        {
            foreach (JProperty testCase in Fixture()["returns"]!.Children<JProperty>())
                yield return testCase.Name;
        }

        // The later runs go through what the first cached on the IR, and the
        // second client reads what the first left there under its own schema.
        [TestCaseSource(nameof(Returns))]
        public void ProbeReturns(string probe)
        {
            string expected = Fixture()["returns"]!.Value<string>(probe)!;
            for (int opened = 0; opened < 2; opened++)
            {
                using NeoClient client = NeoScriptProbeFixture.Client(ExportPath, LocalePath);
                NeoMemberNSFunction function = NeoScriptProbeFixture.Function(client, probe);
                for (int run = 0; run < 3; run++)
                    Assert.AreEqual(expected, function.InvokeStatic(Array.Empty<object?>()));
            }
        }

        [Test]
        public void ClosedClientIsCollectedAfterEveryProbe()
        {
            Assert.That(NeoScriptProbeFixture.HeldAfterClose(ExportPath, LocalePath, Returns()), Is.False);
        }

        private static JObject Fixture() =>
            NeoScriptProbeFixture.Source(Path.Combine(PackageRoot, "property-patterns-parity-fixture.json"));
    }
}
