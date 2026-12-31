// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json;
using NUnit.Framework;
using Unity.Profiling;
using UnityEngine;

namespace NeoCompose.Tests
{
    /// <summary>
    /// Constructor replay over a whole export: every sparse root's replay
    /// on a new client, then the same full replay again on that client.
    /// Reads the export <c>NEO_COMPOSE_REPLAY_BENCHMARK_EXPORT</c> names, or
    /// the sample's. The digests cover what each pass installed, so a change
    /// that should leave replay's output alone can show that it did.
    /// </summary>
    public class ConstructorReplayPerformanceTests
    {
        private const string ExportVariable = "NEO_COMPOSE_REPLAY_BENCHMARK_EXPORT";
        private const string SampleExport = "Assets/Resources/Neo/project.json";
        private const int Trials = 7;

        // Keep the five logical sections separate. A slot can retain a
        // placement after it gives up its row, or just hold a live view.
        private static IEnumerable<(string section, string id, object value)> ReplayState(NeoClient client)
        {
            Dictionary<string, T> Index<T>(string name) =>
                typeof(NeoClient).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(client)
                    as Dictionary<string, T> ?? throw new InvalidOperationException($"Missing replay index '{name}'.");

            var rows = Index<NeoClient.RowSlot>("rowIndex");
            foreach (var entry in rows)
                if (entry.Value.row is { } row)
                    yield return ("virtualValues", entry.Key, row);
            foreach (var entry in rows)
                if (entry.Value.row is not null)
                    yield return ("virtualValueOwnership", entry.Key, entry.Value.owner);
            foreach (var entry in rows)
                if (entry.Value.placement is { } placement)
                    yield return ("virtualClassPlacementByChildId", entry.Key, placement);
            foreach (var entry in Index<HashSet<string>>("virtualFootprintByRoot"))
                yield return ("virtualFootprintByRoot", entry.Key, entry.Value);
            foreach (var entry in rows)
                if (entry.Value.root is { } root)
                    yield return ("virtualRootByFootprintId", entry.Key, root);
        }

        [Test]
        [Explicit("Constructor replay measurement; run serially by name.")]
        public void Performance_WholeExportReplay()
        {
            string path = Environment.GetEnvironmentVariable(ExportVariable) is { Length: > 0 } named ? named : SampleExport;
            ProjectData data = NeoJsonProjectDataSource.FromFile(path).ReadProjectData();
            // An id the export holds is authored and digests as written.
            var authored = new HashSet<string>(
                VersionFourId.Matches(System.IO.File.ReadAllText(path)).Cast<Match>().Select(match => match.Value),
                StringComparer.Ordinal);
            ConstructorInfo construct = typeof(NeoClient)
                .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
                .Single(candidate => candidate.GetParameters().Length == 7);
            static MethodInfo Method(string name) =>
                typeof(NeoClient).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new MissingMethodException(typeof(NeoClient).FullName, name);
            var replay = Method("InitializeVirtualInstanceValues");
            var finish = Method("FinishReplay");
            var publish = Method("PublishClient");
            object[] failClosed = { true };

            var load = new Pass();
            var repeat = new Pass();
            using ProfilerRecorder allocated = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            int replays = 0;
            int constructions = 0;
            int repeatReplays = 0;
            int repeatConstructions = 0;
            // The passes time the replay a game runs, which verifies no shortcut.
            bool verifies = NeoClient.VerifiesReplayShortcuts;
            NeoClient.VerifiesReplayShortcuts = false;
            try
            {
                for (int trial = 0; trial < Trials; trial++)
                {
                    GC.Collect();
                    var client = (NeoClient)construct.Invoke(new object?[]
                    {
                        new Loader(data), null, null, null, null, true, NeoValueOwnership.Save,
                    });
                    try
                    {
                        load.Measure(trial, allocated, () => replay.Invoke(client, failClosed));
                        load.Digest(trial, client, authored);
                        finish.Invoke(client, null);
                        publish.Invoke(client, null);
                        replays = client.VirtualReplayCount;
                        constructions = client.VirtualConstructionCount;
                        repeat.Measure(trial, allocated, () => replay.Invoke(client, failClosed));
                        repeat.Digest(trial, client, authored);
                        repeatReplays = client.VirtualReplayCount - replays;
                        repeatConstructions = client.VirtualConstructionCount - constructions;
                    }
                    finally
                    {
                        client.Dispose();
                    }
                }
            }
            finally
            {
                NeoClient.VerifiesReplayShortcuts = verifies;
            }

            TestContext.WriteLine(
                $"ConstructorReplay export={System.IO.Path.GetFullPath(path)} rows={data.values.Count} " +
                $"replays={replays} constructions={constructions} " +
                $"repeatReplays={repeatReplays} repeatConstructions={repeatConstructions}");
            load.Report("load");
            repeat.Report("repeat");
        }

        /// <summary>One replay pass, measured once per trial.</summary>
        private sealed class Pass
        {
            private readonly double[] milliseconds = new double[Trials];
            private readonly double[] megabytes = new double[Trials];
            private readonly int[] collections = new int[Trials];
            private readonly long started = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            private string? digest;

            internal void Measure(int trial, ProfilerRecorder allocated, Action pass)
            {
                long bytes = allocated.CurrentValue;
                int collected = GC.CollectionCount(0);
                var timer = Stopwatch.StartNew();
                pass();
                milliseconds[trial] = timer.Elapsed.TotalMilliseconds;
                megabytes[trial] = (allocated.CurrentValue - bytes) / 1048576.0;
                collections[trial] = GC.CollectionCount(0) - collected;
            }

            /// <summary>Digests the first and last trials, which must install the same state.</summary>
            internal void Digest(int trial, NeoClient client, HashSet<string> authored)
            {
                if (trial != 0 && trial != Trials - 1)
                    return;
                string installed = Installed(client, started, authored);
                digest ??= installed;
                Assert.AreEqual(digest, installed, "Replay installed different state on a later trial.");
            }

            internal void Report(string name)
            {
                double[] warm = milliseconds.Skip(1).OrderBy(value => value).ToArray();
                double median = (warm[(warm.Length - 1) / 2] + warm[warm.Length / 2]) / 2;
                TestContext.WriteLine(
                    $"ConstructorReplay {name} coldMs={milliseconds[0]:F1} warmMedianMs={median:F1} " +
                    $"warmMinMs={warm[0]:F1} warmMaxMs={warm[^1]:F1} " +
                    $"allocMB={megabytes[Trials - 1]:F1} collections={collections[Trials - 1]} digest={digest} " +
                    $"samplesMs=[{string.Join(",", milliseconds.Select(sample => sample.ToString("F1")))}]");
            }
        }

        // A replay allocates some rows under new ids and stamps them with the
        // time. Neither repeats, so an id the export does not hold is numbered
        // as it appears and a time since the run began reads as "now".
        private static readonly Regex VersionFourId = new("[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[0-9a-f]{4}-[0-9a-f]{12}", RegexOptions.Compiled);
        private static readonly Regex Timestamp = new("\"(createdAt|updatedAt)\":(\\d+)", RegexOptions.Compiled);

        /// <summary>
        /// Two hashes of the rows, ownership, placements and footprints a replay
        /// installed. The first reads them in the order the client holds them.
        /// The second sorts them and reads every allocated id as one mark, so it
        /// stays the same when a change only reorders what replay installs.
        /// </summary>
        private static string Installed(NeoClient client, long started, HashSet<string> authored)
        {
            var allocated = new Dictionary<string, int>(StringComparer.Ordinal);
            string Numbered(Match id)
            {
                if (authored.Contains(id.Value))
                    return id.Value;
                if (!allocated.TryGetValue(id.Value, out int number))
                    allocated[id.Value] = number = allocated.Count;
                return $"#{number}";
            }
            string Unnumbered(Match id) => authored.Contains(id.Value) ? id.Value : "#";
            string Settled(Match time) =>
                long.Parse(time.Groups[2].Value) >= started ? $"\"{time.Groups[1].Value}\":now" : time.Value;
            var content = new List<string>();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var (name, id, value) in ReplayState(client))
            {
                string text = Text(value);
                string line = $"{name}\n{id}\n{text}\n";
                line = Timestamp.Replace(VersionFourId.Replace(line, Numbered), Settled);
                hash.AppendData(Encoding.UTF8.GetBytes(line));
                string held = value is HashSet<string> ids
                    ? string.Join(",", ids.Select(child => VersionFourId.Replace(child, Unnumbered)).OrderBy(id => id, StringComparer.Ordinal))
                    : VersionFourId.Replace(text, Unnumbered);
                content.Add(Timestamp.Replace($"{name}\n{VersionFourId.Replace(id, Unnumbered)}\n{held}\n", Settled));
            }
            string ordered = BitConverter.ToString(hash.GetHashAndReset(), 0, 8).Replace("-", "");
            content.Sort(StringComparer.Ordinal);
            foreach (string line in content)
                hash.AppendData(Encoding.UTF8.GetBytes(line));
            return $"{ordered} content={BitConverter.ToString(hash.GetHashAndReset(), 0, 8).Replace("-", "")}";
        }

        private static string Text(object value) => value switch
        {
            MemberValue row => JsonConvert.SerializeObject(row),
            HashSet<string> ids => string.Join(",", ids),
            string or System.Enum => value.ToString()!,
            NeoClient.VirtualClassPlacement p => string.Join("|", p.rootId, p.path, p.parentValueId, p.identity,
                p.identityScope?.Id, p.schemaKey, p.member.id, p.ownership, p.parentOwnership),
            _ => throw new InvalidOperationException($"Unexpected replay state {value.GetType()}."),
        };

        private sealed class Loader : INeoSaveLoader
        {
            internal Loader(ProjectData schema) => Schema = schema;

            public ProjectData Schema
            {
                get;
            }

            public string CustomId => "constructor-replay-benchmark";

            public Awaitable<string?> LoadSaveContentAsync() => NeoAwaitable.FromResult<string?>(null);

            public Awaitable CommitSaveContentAsync(string content, bool replaceSnapshot) => NeoAwaitable.Completed();
        }
    }
}
