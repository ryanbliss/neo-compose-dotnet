// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Unity.Profiling;

namespace NeoCompose.Tests
{
    /// <summary>
    /// Times each static <c>Probe</c> function of
    /// <c>evaluator-performance-source.json</c>, one evaluator workload per
    /// function. The CLI compiled the export from that source and pinned
    /// every return.
    /// </summary>
    public class NeoScriptEvaluatorPerformanceTests
    {
        private const string PackageRoot = "Packages/com.ryanbliss.neocompose/Tests";
        private const int Samples = 9;
        private const double SampleMs = 20;

        public static IEnumerable<string> Probes()
        {
            foreach (JProperty probe in Fixture()["returns"]!.Children<JProperty>())
                yield return probe.Name;
        }

        [TestCaseSource(nameof(Probes))]
        public void ProbeReturnsItsPinnedValue(string probe)
        {
            using NeoClient client = Client();
            NeoMemberNSFunction function = Function(client, probe);
            object? pinned = Fixture()["returns"]![probe]!.ToObject<object>();
            object?[] none = Array.Empty<object?>();

            Assert.AreEqual(pinned, function.InvokeStatic(none));
            // A site that caches a resolution is IR or lives as long as it,
            // so a repeat of the same script leaves the client holding no more.
            int sites = client.SchemaResolutionSiteCount;
            Assert.AreEqual(pinned, function.InvokeStatic(none));
            Assert.AreEqual(sites, client.SchemaResolutionSiteCount);
        }

        [Test]
        public void ClosedClientIsCollectedAfterEveryProbe()
        {
            Assert.That(
                NeoScriptProbeFixture.HeldAfterClose(Path.Combine(PackageRoot, "evaluator-performance-export.json"), null, Probes()),
                Is.False);
        }

        [Test]
        [Explicit("Evaluator measurement; run serially by name.")]
        public void Performance_EveryProbe()
        {
            using NeoClient client = Client();
            string? only = Environment.GetEnvironmentVariable("NEO_COMPOSE_EVALUATOR_BENCHMARK_PROBES");
            using ProfilerRecorder allocated = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            object?[] none = Array.Empty<object?>();
            foreach (JProperty pinned in Fixture()["returns"]!.Children<JProperty>())
            {
                if (only is { Length: > 0 } && !only.Split(',').Contains(pinned.Name))
                    continue;
                NeoMemberNSFunction function = Function(client, pinned.Name);
                for (int warm = 0; warm < 5; warm++)
                    Assert.AreEqual(pinned.Value.ToObject<object>(), function.InvokeStatic(none));
                var timer = Stopwatch.StartNew();
                function.InvokeStatic(none);
                int calls = Math.Max(1, (int)(SampleMs / Math.Max(timer.Elapsed.TotalMilliseconds, 0.0001)));
                var micros = new double[Samples];
                var bytes = new long[Samples];
                for (int sample = 0; sample < Samples; sample++)
                {
                    long before = allocated.CurrentValue;
                    timer.Restart();
                    for (int call = 0; call < calls; call++)
                        function.InvokeStatic(none);
                    timer.Stop();
                    micros[sample] = timer.Elapsed.TotalMilliseconds * 1000 / calls;
                    bytes[sample] = (allocated.CurrentValue - before) / calls;
                }
                Array.Sort(micros);
                Array.Sort(bytes);
                TestContext.WriteLine(
                    $"EvalBench {pinned.Name} medianUs={micros[Samples / 2]:F2} minUs={micros[0]:F2} maxUs={micros[Samples - 1]:F2} " +
                    $"bytes={bytes[Samples / 2]} calls={calls}");
            }
        }

        private static NeoMemberNSFunction Function(NeoClient client, string name) =>
            NeoScriptProbeFixture.Function(client, name);

        private static NeoClient Client() =>
            NeoScriptProbeFixture.Client(Path.Combine(PackageRoot, "evaluator-performance-export.json"));

        private static JObject Fixture() =>
            NeoScriptProbeFixture.Source(Path.Combine(PackageRoot, "evaluator-performance-source.json"));
    }

    /// <summary>
    /// Loads a probe fixture: a source file whose <c>returns</c> pins each
    /// static <c>Probe</c> function's value, and the export the CLI compiled
    /// from that source.
    /// </summary>
    internal static class NeoScriptProbeFixture
    {
        internal static NeoMemberNSFunction Function(NeoClient client, string name)
        {
            Member function = client.members.Values.Single(member =>
                member is NSFunctionMember && member.name == name);
            return NeoMemberNSFunction.GetOrCreateStatic(client, function.id);
        }

        /// <summary>A client over the export, localized from <paramref name="localePath"/> when given.</summary>
        internal static NeoClient Client(string exportPath, string? localePath = null)
        {
            ProjectData data = NeoTestExport.ReadShared(exportPath);
            NeoLocalization? localization = localePath is null
                ? null
                : NeoLocalization.LoadMain(data.localization, new LocaleSource(localePath));
            return NeoTestSaveStack.ClientFromSchema(data, assumeCurrentSchema: false, localization: localization);
        }

        internal static JObject Source(string sourcePath) =>
            JObject.Parse(File.ReadAllText(sourcePath));

        /// <summary>
        /// Runs <paramref name="names"/> twice on a client of its own, closes
        /// it and reports whether anything still holds it. Every client of a
        /// project shares its IR, so nothing a run leaves on the IR may hold
        /// the client that ran it.
        /// </summary>
        internal static bool HeldAfterClose(string exportPath, string? localePath, IEnumerable<string> names)
        {
            WeakReference closed = WeakLifetime.OnTemporaryStack(() => RunAndClose(exportPath, localePath, names));
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            return closed.IsAlive;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference RunAndClose(string exportPath, string? localePath, IEnumerable<string> names)
        {
            NeoClient client = Client(exportPath, localePath);
            object?[] none = Array.Empty<object?>();
            foreach (string name in names)
            {
                NeoMemberNSFunction function = Function(client, name);
                function.InvokeStatic(none);
                function.InvokeStatic(none);
            }
            client.Dispose();
            return new WeakReference(client);
        }

        private sealed class LocaleSource : INeoLocalizationLocaleFileSource
        {
            private readonly string path;

            internal LocaleSource(string path) => this.path = path;

            public bool TryLoadResourcesLocale(ProjectLocalizationExport localization, string locale, out ProjectLocalizationLocaleFile? file)
            {
                file = JsonConvert.DeserializeObject<ProjectLocalizationLocaleFile>(File.ReadAllText(path));
                return true;
            }

            public Task<ProjectLocalizationLocaleFile?> LoadStreamingAssetsLocaleAsync(
                ProjectLocalizationExport localization, string locale, string streamingAssetsRelativePath)
                => Task.FromResult<ProjectLocalizationLocaleFile?>(null);
        }
    }
}
