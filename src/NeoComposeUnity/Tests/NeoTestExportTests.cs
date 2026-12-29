// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace NeoCompose.Tests
{
    public class NeoTestExportTests
    {
        private const string PackageRoot = "Packages/com.ryanbliss.neocompose/Tests/";

        public static IEnumerable<TestCaseData> Corpora()
        {
            TestCaseData Case(string name, string json) => new TestCaseData(json).SetName($"SplitMatchesTheParsedTree({name})");
            yield return Case("empty", "{}");
            yield return Case("escaped names", @"{""val\u0075es"":{""a"":{""id"":""a""}},""value\u0050artitions"":{""w\u006frld"":{""b"":{""id"":""b""}},""q\""uote"":{}},""m\u0065mbers"":{}}");
            yield return Case("rows that are null", @"{""values"":null,""valuePartitions"":null,""members"":null}");
            yield return Case("null partition", @"{""valuePartitions"":{""a"":null}}");
            yield return Case("repeated names", @"{""values"":{""a"":1},""members"":{""a"":1},""values"":{""b"":2},""members"":{""b"":2},""valuePartitions"":{""p"":{""a"":1},""p"":{""b"":2}}}");
            yield return Case("repeated partitions", @"{""valuePartitions"":{""a"":{}},""valuePartitions"":{""b"":{}}}");
            yield return Case("repeated partitions, then empty", @"{""valuePartitions"":{""a"":{}},""valuePartitions"":{}}");
            yield return Case("repeated partitions, then null", @"{""valuePartitions"":{""a"":{}},""valuePartitions"":null}");
            yield return Case("partitions that are a list", @"{""valuePartitions"":[{""a"":1}],""values"":{""b"":2}}");
            yield return Case("old partition index", @"{""partitions"":[{""key"":""a"",""file"":""b""}],""values"":{}}");
            yield return Case("brackets in strings", "{ \"members\" : { \"a\" : \"}],{\\\"\\\\\" } ,\n \"values\" : { \"b\" : [ \"]\" , 1.50, -0, 1e3, true ] } }");
            yield return Case("single quotes", "{'values':{'a':{'id':'a'}},'metadata':{'schemaVersion':1}}");
            yield return Case("deep", "{\"values\":{\"a\":" + new string('[', 200) + new string(']', 200) + "}}");
            foreach (string file in new[] { "sequence-generated-export.json", "owned-collection-references-export.json" })
                yield return Case(file, File.ReadAllText(PackageRoot + file));
        }

        [TestCaseSource(nameof(Corpora))]
        public void SplitMatchesTheParsedTree(string json)
        {
            var (project, partitions) = NeoTestExport.Split(json);
            var (expectedProject, expectedPartitions) = SplitTree(json);

            Assert.IsTrue(JToken.DeepEquals(Parse(expectedProject), Parse(project)), project);
            CollectionAssert.AreEquivalent(expectedPartitions.Keys, partitions.Keys);
            foreach (string file in expectedPartitions.Keys)
                Assert.IsTrue(JToken.DeepEquals(Parse(expectedPartitions[file]), Parse(partitions[file])), partitions[file]);
        }

        [TestCase("{\"values\":{}} extra")]
        [TestCase("{\"values\":{\"a\":[1}}")]
        [TestCase("{\"members\":{\"a\" 1}}")]
        [TestCase("{\"values\":{\"a\":\"b}}")]
        public void SplitRefusesWhatTheSdkRefuses(string json)
        {
            Assert.Throws<JsonReaderException>(() => SplitTree(json));
            Assert.Throws<JsonReaderException>(() => NeoTestExport.Split(json));
        }

        /// <summary>The SDK's tree reader accepts a document that stops early, so the split checks for it.</summary>
        [TestCase("{\"values\":{}")]
        [TestCase("{\"values\":{\"a\":[")]
        [TestCase("{\"valuePartitions\":{\"a\":{}")]
        [TestCase("")]
        public void SplitRefusesATruncatedDocument(string json) =>
            Assert.Catch<JsonException>(() => NeoTestExport.Split(json));

        private static JToken Parse(string json) => NeoInterningJsonReader.Deserialize<JToken>(json)!;

        /// <summary>The same split, made plainly from the whole document's tree.</summary>
        private static (string projectJson, Dictionary<string, string> partitionJsonByFile) SplitTree(string json)
        {
            var root = (JObject)Parse(json);
            const string mainFile = NeoProjectExportContract.MainPartitionFile;
            var files = new Dictionary<string, string> { [mainFile] = (root["values"] as JObject ?? new JObject()).ToString(Formatting.None) };
            var index = new JArray { new JObject { ["key"] = null, ["file"] = mainFile } };
            foreach (JProperty partition in (root["valuePartitions"] as JObject)?.Properties() ?? Enumerable.Empty<JProperty>())
            {
                string file = $"Partitions/partition-{index.Count}.json";
                index.Add(new JObject { ["key"] = partition.Name, ["file"] = file });
                files[file] = partition.Value.ToString(Formatting.None);
            }
            root.Remove("values");
            root.Remove("valuePartitions");
            root["partitions"] = index;
            return (root.ToString(Formatting.None), files);
        }
    }
}
