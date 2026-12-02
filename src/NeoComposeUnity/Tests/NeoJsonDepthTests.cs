// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    /// <summary>
    /// ryanbliss/neo-compose-dotnet#472. Projects and saves share one depth
    /// limit: a compiled body at the compiler's 192 levels inside 64 levels
    /// of export or save.
    /// </summary>
    public class NeoJsonDepthTests
    {
        public static IEnumerable<TestCaseData> Readers()
        {
            yield return new TestCaseData((Func<string, JToken?>)(json => NeoInterningJsonReader.Deserialize<JToken>(json))).SetName("Project");
            yield return new TestCaseData((Func<string, JToken?>)(json => NeoInterningJsonReader.DeserializeSave<JToken>(json))).SetName("Save");
            yield return new TestCaseData((Func<string, JToken?>)(json => NeoInterningJsonReader.DeserializeSave<JToken>(json, NeoSaveJson.ContentSettings))).SetName("GameSave");
        }

        [TestCaseSource(nameof(Readers))]
        public void ReadsTheSharedLimit(Func<string, JToken?> read)
        {
            Assert.That(read(Nested(NeoInterningJsonReader.MaxReadDepth)), Is.Not.Null);
            Assert.Throws<JsonReaderException>(() => read(Nested(NeoInterningJsonReader.MaxReadDepth + 1)));
        }

        /// <summary><paramref name="depth"/> nested objects.</summary>
        internal static string Nested(int depth) =>
            string.Concat(Enumerable.Repeat("{\"a\":", depth - 1)) + "{}" + new string('}', depth - 1);
    }
}
