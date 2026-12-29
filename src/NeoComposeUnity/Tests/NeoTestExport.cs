// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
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
        /// path. Copies each part from token to token, because building a large
        /// corpus's tree takes longer than the parse that follows.
        /// </summary>
        internal static (string projectJson, Dictionary<string, string> partitionJsonByFile) Split(string corpusJson)
        {
            var project = new Dictionary<string, string>(StringComparer.Ordinal);
            var partitions = new Dictionary<string, string>(StringComparer.Ordinal);
            string main = "{}";
            using JsonTextReader reader = Reader(corpusJson);
            reader.Read();
            foreach (string name in MemberNames(reader))
            {
                if (name == "values")
                {
                    bool holdsRows = reader.TokenType == JsonToken.StartObject;
                    string rows = CopyValue(reader);
                    main = holdsRows ? rows : "{}";
                }
                else if (name == "valuePartitions")
                {
                    // A repeated name replaces the earlier value, as it does in a tree.
                    partitions.Clear();
                    if (reader.TokenType != JsonToken.StartObject)
                        reader.Skip();
                    else
                        foreach (string key in MemberNames(reader))
                            partitions[key] = CopyValue(reader);
                }
                else
                {
                    project[name] = CopyValue(reader);
                }
            }
            RequireEnd(reader);

            const string mainFile = NeoProjectExportContract.MainPartitionFile;
            var partitionJsonByFile = new Dictionary<string, string>(StringComparer.Ordinal) { [mainFile] = main };
            var index = new JArray { new JObject { ["key"] = null, ["file"] = mainFile } };
            foreach (var partition in partitions)
            {
                string file = $"Partitions/partition-{index.Count}.json";
                index.Add(new JObject { ["key"] = partition.Key, ["file"] = file });
                partitionJsonByFile[file] = partition.Value;
            }
            project["partitions"] = index.ToString(Formatting.None);
            return ("{" + string.Join(",", project.Select(part => JsonConvert.ToString(part.Key) + ":" + part.Value)) + "}", partitionJsonByFile);
        }

        /// <summary>Reads a document token by token, to the depth the SDK reads.</summary>
        internal static JsonTextReader Reader(string json) => new(new StringReader(json))
        {
            DateParseHandling = DateParseHandling.None,
            MaxDepth = NeoInterningJsonReader.MaxReadDepth,
        };

        /// <summary>
        /// Each member name of the object <paramref name="reader"/> is at, with
        /// the reader on that member's value. The caller reads the value to its end.
        /// </summary>
        internal static IEnumerable<string> MemberNames(JsonTextReader reader)
        {
            if (reader.TokenType != JsonToken.StartObject)
                throw new JsonReaderException($"Expected an object at '{reader.Path}', not {reader.TokenType}.");
            while (reader.Read() && reader.TokenType == JsonToken.PropertyName)
            {
                string name = (string)reader.Value!;
                reader.Read();
                yield return name;
            }
        }

        /// <summary>
        /// Refuses a document that stops inside its root value or goes on
        /// after it.
        /// </summary>
        internal static void RequireEnd(JsonTextReader reader)
        {
            if (reader.Depth != 0 || reader.Read())
                throw new JsonReaderException($"The document does not end with its root value, at '{reader.Path}'.");
        }

        private static string CopyValue(JsonTextReader reader)
        {
            var text = new StringWriter(CultureInfo.InvariantCulture);
            using var writer = new JsonTextWriter(text);
            writer.WriteToken(reader);
            return text.ToString();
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
        /// <remarks>
        /// Running a compiled body fills the runtime's own caches on it, as it
        /// does when a game's clients share a project. The next client can't
        /// tell: each cache follows from the body alone, or is checked against
        /// the asking client before use, or is a buffer emptied before reuse.
        /// A case that leaves anything more takes its own copy. Known ones are
        /// the <c>ordering</c> of a query over a primitive key, the comparer or
        /// culture a stored row was read as, and a stored boxed collection the
        /// case changes.
        /// </remarks>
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
