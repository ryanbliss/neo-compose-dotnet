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

        // A partition and a save convert their parsed rows to typed values at
        // the same limit, past Json.NET's default of 64.
        [Test]
        public void PartitionLoadsATypedRowWithADeepBody()
        {
            var partitions = new NeoValuePartitions(
                new Dictionary<string, string> { ["scene"] = "scene.json" },
                _ => DeepClosureRows());
            Assert.That(partitions.Load("scene").Rows["closure"], Is.InstanceOf<DelegateMemberValue>());
        }

        [Test]
        public void SaveDeserializesATypedRowWithADeepBody()
        {
            LocalGameSave save = LocalGameSaveLoader.Load("{\"values\":" + DeepClosureRows() + "}");
            Assert.That(save.TryDeserializeValues(out Dictionary<string, MemberValue> rows), Is.True);
            Assert.That(rows["closure"], Is.InstanceOf<DelegateMemberValue>());
        }

        // The typed conversions keep a game's JsonConvert.DefaultSettings.
        [Test]
        public void TypedConversionsKeepTheDefaultSettings()
        {
            var counter = new CountingRowsConverter();
            Func<JsonSerializerSettings>? previous = JsonConvert.DefaultSettings;
            JsonConvert.DefaultSettings = () => new JsonSerializerSettings
            {
                Converters = { counter },
            };
            try
            {
                new NeoValuePartitions(
                    new Dictionary<string, string> { ["scene"] = "scene.json" },
                    _ => DeepClosureRows()).Load("scene");
                LocalGameSaveLoader.Load("{\"values\":" + DeepClosureRows() + "}").TryDeserializeValues(out _);
            }
            finally
            {
                JsonConvert.DefaultSettings = previous;
            }
            Assert.That(counter.Reads, Is.EqualTo(2));
        }

        private sealed class CountingRowsConverter : JsonConverter<Dictionary<string, MemberValue>>
        {
            public int Reads;

            public override Dictionary<string, MemberValue> ReadJson(
                JsonReader reader,
                Type objectType,
                Dictionary<string, MemberValue>? existingValue,
                bool hasExistingValue,
                JsonSerializer serializer)
            {
                Reads++;
                reader.Skip();
                return new Dictionary<string, MemberValue>();
            }

            public override void WriteJson(JsonWriter writer, Dictionary<string, MemberValue>? value, JsonSerializer serializer) =>
                throw new NotSupportedException();
        }

        /// <summary>One closure row with <see cref="DeepBody"/>.</summary>
        private static string DeepClosureRows() =>
            "{\"closure\":{\"id\":\"closure\",\"mapKey\":\"scene\",\"value\":{\"action\":" + DeepBody() + "}}}";

        /// <summary>A compiled body returning a 30-term nested sum, 4 levels a term.</summary>
        private static string DeepBody()
        {
            const string one = "{\"type\":\"value\",\"value\":{\"typeInfo\":{\"type\":2,\"required\":true},\"value\":1}}";
            string sum = one;
            for (int term = 1; term < 30; term++)
                sum = "{\"type\":\"operation\",\"operation\":{\"type\":\"arithmetic\",\"arithmetic\":{\"type\":\"+\",\"pointers\":[" + sum + "," + one + "],\"numeric\":\"int\"}}}";
            return "{\"compilerRevision\":" + FunctionWithReturnType.CurrentCompilerRevision
                + ",\"parameters\":[],\"instructions\":[{\"type\":\"return\",\"pointer\":" + sum
                + "}],\"typeInfo\":{\"type\":2,\"required\":true}}";
        }

        /// <summary><paramref name="depth"/> nested objects.</summary>
        internal static string Nested(int depth) =>
            string.Concat(Enumerable.Repeat("{\"a\":", depth - 1)) + "{}" + new string('}', depth - 1);
    }
}
