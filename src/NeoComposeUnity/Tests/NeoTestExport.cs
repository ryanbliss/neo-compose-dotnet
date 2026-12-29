// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace NeoCompose.Tests
{
    /// <summary>
    /// Test corpora stay one readable document: the export's
    /// <c>project.json</c> fields plus <c>values</c> (main's rows) and an
    /// optional <c>valuePartitions</c> object of named partitions' rows. This
    /// splits one into the files <c>neo export</c> writes (P100 §4).
    /// </summary>
    internal static class NeoTestExport
    {
        /// <summary>
        /// The corpus's <c>project.json</c> and partition files, keyed by index
        /// path. Each file keeps the corpus's own text, so splitting a large
        /// corpus costs one scan and no second parse.
        /// </summary>
        internal static (string projectJson, Dictionary<string, string> partitionJsonByFile) Split(string corpusJson)
        {
            var partitionJsonByFile = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [NeoProjectExportContract.MainPartitionFile] = "{}",
            };
            var index = new JArray
            {
                new JObject
                {
                    ["key"] = null,
                    ["file"] = NeoProjectExportContract.MainPartitionFile,
                },
            };
            var project = new StringBuilder("{");
            foreach (var (name, value) in Members(corpusJson, 0))
            {
                if (name == "\"values\"")
                {
                    if (corpusJson[value.start] == '{')
                        partitionJsonByFile[NeoProjectExportContract.MainPartitionFile] = corpusJson.Substring(value.start, value.length);
                }
                else if (name == "\"valuePartitions\"")
                {
                    if (corpusJson[value.start] != '{')
                        continue;
                    foreach (var (partition, rows) in Members(corpusJson, value.start))
                    {
                        string file = $"Partitions/partition-{index.Count}.json";
                        index.Add(new JObject
                        {
                            ["key"] = JToken.Parse(partition),
                            ["file"] = file,
                        });
                        partitionJsonByFile[file] = corpusJson.Substring(rows.start, rows.length);
                    }
                }
                else if (name != "\"partitions\"")
                {
                    project.Append(name).Append(':').Append(corpusJson, value.start, value.length).Append(',');
                }
            }
            project.Append("\"partitions\":").Append(index.ToString(Formatting.None)).Append('}');
            return (project.ToString(), partitionJsonByFile);
        }

        /// <summary>
        /// The quoted name and the value's place of each member of the object
        /// at or after <paramref name="index"/>.
        /// </summary>
        private static IEnumerable<(string name, (int start, int length) value)> Members(string json, int index)
        {
            index = json.IndexOf('{', index) + 1;
            while (true)
            {
                while (json[index] == ',' || char.IsWhiteSpace(json[index]))
                    index++;
                if (json[index] == '}')
                    yield break;
                int nameEnd = StringEnd(json, index);
                string name = json.Substring(index, nameEnd - index);
                int start = json.IndexOf(':', nameEnd) + 1;
                while (char.IsWhiteSpace(json[start]))
                    start++;
                index = ValueEnd(json, start);
                yield return (name, (start, index - start));
            }
        }

        private static int ValueEnd(string json, int index)
        {
            int depth = 0;
            while (true)
            {
                switch (json[index])
                {
                    case '"':
                        index = StringEnd(json, index);
                        continue;
                    case '{' or '[':
                        depth++;
                        break;
                    case ',' when depth == 0:
                        return index;
                    case '}' or ']':
                        if (depth-- == 0)
                            return index;
                        break;
                }
                index++;
            }
        }

        private static int StringEnd(string json, int quote)
        {
            int index = quote + 1;
            while (json[index] != '"')
                index += json[index] == '\\' ? 2 : 1;
            return index + 1;
        }

        internal static NeoJsonProjectDataSource Source(string corpusJson)
        {
            var (projectJson, partitionJsonByFile) = Split(corpusJson);
            return new NeoJsonProjectDataSource(projectJson, partitionJsonByFile);
        }

        private const int MaxParsed = 16;

        private static readonly Dictionary<string, ProjectData> ParsedByJson = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, ProjectData> SharedByPath = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, JObject> JsonByPath = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, ProjectLocalizationLocaleFile> LocalesByPath = new(StringComparer.Ordinal);
        private static readonly HashSet<ProjectData> ValidatedShared = new();

        /// <summary>
        /// The caller's own copy of a corpus, free to edit. Parsing a large
        /// corpus takes about ten times as long as copying it, so a corpus is
        /// parsed once per fixture. No client ever opens that parsed original.
        /// </summary>
        internal static ProjectData Read(string corpusJson)
        {
            if (!ParsedByJson.TryGetValue(corpusJson, out ProjectData? parsed))
            {
                parsed = Source(corpusJson).ReadProjectData();
                // Fixtures that build a corpus per test must not keep them all.
                if (ParsedByJson.Count == MaxParsed)
                    ParsedByJson.Clear();
                ParsedByJson.Add(corpusJson, parsed);
            }
            return NeoTestCopy.Of(parsed);
        }

        /// <summary>
        /// The corpus file at <paramref name="path"/>, one instance per fixture
        /// or parameterized group (<see cref="NeoTestRunReset"/> releases it). Clients of a
        /// shared instance also share what they derive from the schema, so
        /// parity fixtures open one per case. Treat it as read-only: a test
        /// that edits the schema or its members takes its own copy with
        /// <see cref="Read"/>.
        /// </summary>
        internal static ProjectData ReadShared(string path) =>
            ReadShared(Path.GetFullPath(path), () => Read(File.ReadAllText(path)));

        /// <summary>
        /// A read-only corpus that <paramref name="create"/> builds, such as an
        /// export with edited members, kept under <paramref name="key"/> as
        /// long.
        /// </summary>
        internal static ProjectData ReadShared(string key, Func<ProjectData> create)
        {
            if (!SharedByPath.TryGetValue(key, out ProjectData? data))
            {
                data = create();
                SharedByPath.Add(key, data);
            }
            return data;
        }

        /// <summary>
        /// Checks the schema contracts <paramref name="client"/> opened. A
        /// shared corpus is read-only, so its first client checks it for all.
        /// </summary>
        internal static void ValidateSchema(NeoClient client, ProjectData schema)
        {
            if (ValidatedShared.Contains(schema))
                return;
            client.ValidateSchemaContracts();
            if (SharedByPath.ContainsValue(schema))
                ValidatedShared.Add(schema);
        }

        /// <summary>A JSON file parsed once per fixture. Every caller shares it, so treat it as read-only.</summary>
        internal static JObject ReadJson(string path)
        {
            string key = Path.GetFullPath(path);
            if (!JsonByPath.TryGetValue(key, out JObject? json))
            {
                json = JObject.Parse(File.ReadAllText(key));
                JsonByPath.Add(key, json);
            }
            return json;
        }

        /// <summary>
        /// <paramref name="schema"/>'s main locale from the locale file
        /// <c>neo export</c> wrote at <paramref name="path"/>. The file is
        /// parsed once per fixture; localization only reads it.
        /// </summary>
        internal static NeoLocalization Localization(ProjectData schema, string path) =>
            NeoLocalization.LoadMain(schema.localization, new LocaleSource(path));

        private sealed class LocaleSource : INeoLocalizationLocaleFileSource
        {
            private readonly string path;

            internal LocaleSource(string path) => this.path = path;

            public bool TryLoadResourcesLocale(ProjectLocalizationExport localization, string locale, out ProjectLocalizationLocaleFile? file)
            {
                if (!LocalesByPath.TryGetValue(path, out file))
                {
                    file = JsonConvert.DeserializeObject<ProjectLocalizationLocaleFile>(File.ReadAllText(path))!;
                    LocalesByPath.Add(path, file);
                }
                return true;
            }

            public Task<ProjectLocalizationLocaleFile?> LoadStreamingAssetsLocaleAsync(
                ProjectLocalizationExport localization, string locale, string streamingAssetsRelativePath)
                => Task.FromResult<ProjectLocalizationLocaleFile?>(null);
        }

        /// <summary>
        /// Drops the instances clients opened. The next reader gets a new copy
        /// of the parsed original, so no group of cases reads rows or caches
        /// that another group's clients left on a shared schema.
        /// </summary>
        internal static void ReleaseShared()
        {
            SharedByPath.Clear();
            ValidatedShared.Clear();
        }

        /// <summary>Drops the shared instances and the parsed files they come from.</summary>
        internal static void ReleaseParsed()
        {
            ReleaseShared();
            ParsedByJson.Clear();
            JsonByPath.Clear();
            LocalesByPath.Clear();
        }

        /// <summary>A store's source over a corpus, whose schema is a copy from <see cref="Read"/>.</summary>
        internal sealed class CorpusSource : IProjectDataSource, IParsedProjectDataSource
        {
            private readonly string corpusJson;
            private ProjectData? schema;
            private NeoJsonProjectDataSource? files;

            internal CorpusSource(string corpusJson) => this.corpusJson = corpusJson;

            private NeoJsonProjectDataSource Files => files ??= Source(corpusJson);

            public Awaitable<string> ReadProjectJsonAsync() => Files.ReadProjectJsonAsync();

            public string ReadPartitionJson(string file) => Files.ReadPartitionJson(file);

            Awaitable<ProjectData> IParsedProjectDataSource.ReadProjectDataAsync() =>
                NeoAwaitable.FromResult(schema ??= Read(corpusJson));
        }

        /// <summary>
        /// Named partitions over in-memory rows keyed by partition key, for
        /// schemas built in code. Each file read is recorded in <paramref name="reads"/>.
        /// </summary>
        internal static NeoValuePartitions Partitions(
            IReadOnlyDictionary<string, JToken> rowsByKey,
            List<string>? reads = null)
        {
            var fileByKey = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string key in rowsByKey.Keys)
            {
                fileByKey.Add(key, key);
            }
            return new NeoValuePartitions(fileByKey, file =>
            {
                reads?.Add(file);
                return rowsByKey[file].ToString(Formatting.None);
            });
        }

        /// <summary>Writes the split export into <paramref name="directory"/> as <c>neo export</c> lays it out.</summary>
        internal static void Write(string directory, string corpusJson)
        {
            var (projectJson, partitionJsonByFile) = Split(corpusJson);
            Directory.CreateDirectory(Path.Combine(directory, "Partitions"));
            File.WriteAllText(Path.Combine(directory, "project.json"), projectJson);
            foreach (var pair in partitionJsonByFile)
            {
                File.WriteAllText(Path.Combine(directory, pair.Key), pair.Value);
            }
        }
    }
}
