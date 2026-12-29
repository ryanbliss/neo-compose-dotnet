// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Diagnostics;
using NUnit.Framework;
using Unity.Profiling;

namespace NeoCompose.Tests
{
    /// <summary>Times string reads for the explicit text read measurements.</summary>
    internal static class TextBench
    {
        private const int Samples = 15;
        private const double SampleMs = 20;
        private const double WarmupMs = 200;

        /// <summary>Times each probe after checking it reads its expected text.</summary>
        internal static void Run((string Name, string Expected, Func<string?> Read)[] probes)
        {
            // Every probe runs long enough for the JIT to finish tiering the
            // code it shares with the others before any is timed.
            foreach (var probe in probes)
            {
                Assert.AreEqual(probe.Expected, probe.Read(), probe.Name);
                var warmup = Stopwatch.StartNew();
                while (warmup.Elapsed.TotalMilliseconds < WarmupMs)
                    probe.Read();
            }
            using ProfilerRecorder allocated = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            var calls = new int[probes.Length];
            for (int p = 0; p < probes.Length; p++)
            {
                var timer = Stopwatch.StartNew();
                for (int call = 0; call < 100; call++)
                    probes[p].Read();
                calls[p] = Math.Max(100, (int)(SampleMs * 100 / Math.Max(timer.Elapsed.TotalMilliseconds, 0.0001)));
            }
            // Samples take turns across probes, so a slow stretch of the
            // machine lands on every probe instead of on one.
            var nanos = new double[probes.Length][];
            var bytes = new long[probes.Length][];
            for (int p = 0; p < probes.Length; p++)
            {
                nanos[p] = new double[Samples];
                bytes[p] = new long[Samples];
            }
            var clock = new Stopwatch();
            for (int sample = 0; sample < Samples; sample++)
            {
                for (int p = 0; p < probes.Length; p++)
                {
                    Func<string?> read = probes[p].Read;
                    int count = calls[p];
                    long before = allocated.CurrentValue;
                    clock.Restart();
                    for (int call = 0; call < count; call++)
                        read();
                    clock.Stop();
                    nanos[p][sample] = clock.Elapsed.TotalMilliseconds * 1_000_000 / count;
                    bytes[p][sample] = (allocated.CurrentValue - before) / count;
                }
            }
            for (int p = 0; p < probes.Length; p++)
            {
                Array.Sort(nanos[p]);
                Array.Sort(bytes[p]);
                TestContext.WriteLine(
                    $"TextBench {probes[p].Name} medianNs={nanos[p][Samples / 2]:F1} minNs={nanos[p][0]:F1} maxNs={nanos[p][Samples - 1]:F1} " +
                    $"bytes={bytes[p][Samples / 2]} calls={calls[p]}");
            }
        }
    }
}
