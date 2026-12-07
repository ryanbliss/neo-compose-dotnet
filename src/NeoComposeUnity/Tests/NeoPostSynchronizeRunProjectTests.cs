// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Unity.Editor;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace Assets.Scripts.Neo
{
    /// <summary>
    /// Test-owned generated-partial extension: each of the test export's two
    /// heroes requests one task when a post-sync run synchronizes it, as
    /// Neowyn's area grids each request a navigation task.
    /// </summary>
    public partial class Hero
    {
        public override void OnDidSynchronize()
        {
            NeoPostSynchronizeTasks.Request(
                global::NeoCompose.Tests.NeoPostSynchronizeRunProjectTests.Kind,
                valueId ?? throw new InvalidOperationException(
                    "A synchronized hero has no value id."),
                $"Read hero {valueId}");
        }
    }
}

namespace NeoCompose.Tests
{
    /// <summary>
    /// One whole-project load per post-sync run (T785): the processor's run
    /// gives the project it loaded to every task it dispatches, the same
    /// instance, and disposes it after the last task and before the preview
    /// refresh. A save that changes only data runs once; a save that changes
    /// generated C# is compiled, and the domain reload resumes its run.
    /// </summary>
    public sealed class NeoPostSynchronizeRunProjectTests
    {
        internal const string Kind = "tests.run-project";
        private const string FirstHero = "v-dict";
        private const string SecondHero = "v-elem-champion-fire";

        [Test]
        public async Task Parse_RunsOnAPoolThreadAndResumesOnTheCallersThread()
        {
            var source = NeoPostSynchronizeTestProject.Source();
            Thread testThread = Thread.CurrentThread;
            Thread? parseThread = null;
            bool parsedOnPoolThread = false;

            ProjectData parsed = await NeoComposePostSynchronizeProcessor.ParseProjectDataAsync(
                () =>
                {
                    parseThread = Thread.CurrentThread;
                    parsedOnPoolThread = Thread.CurrentThread.IsThreadPoolThread;
                    return source.ReadProjectData();
                },
                CancellationToken.None);

            Assert.IsTrue(parsedOnPoolThread, "The parse did not run on a thread-pool thread.");
            Assert.AreNotSame(testThread, parseThread, "The parse ran on the test's thread.");
            Assert.AreSame(
                testThread,
                Thread.CurrentThread,
                "The read did not resume on the test's thread.");
            Assert.AreSame(
                source.ReadProjectData(),
                parsed,
                "The read did not return the parse the source keeps.");
        }

        [Test]
        public async Task TokenCancelledWhileParsing_EndsTheReadAndNoLoadFollows()
        {
            var run = new RunHarness();
            var generation = run.Schedule();
            using var cancellation = new CancellationTokenSource();
            bool parsed = false;

            await AssertThrows<OperationCanceledException>(run.RunAsync(
                generation,
                cancellation.Token,
                source =>
                {
                    cancellation.Cancel();
                    ProjectData projectData = source.ReadProjectData();
                    parsed = true;
                    return projectData;
                }));

            Assert.IsTrue(parsed, "The parse did not run.");
            Assert.AreEqual(0, run.LoadsStarted, "A load followed a cancelled parse.");
            Assert.AreEqual(0, run.Loads.Count);
        }

        [Test]
        public async Task DataOnlyExport_OneLoadServesBothTasksAndIsDisposedBeforePreviewRefresh()
        {
            var run = new RunHarness();
            var generation = run.Schedule();
            var handled = new List<HandledTask>();
            using var registration = NeoPostSynchronizeTaskHandlers.Register(
                Kind,
                (context, _) =>
                {
                    handled.Add(HandledTask.Read(context));
                    return NeoAwaitable.Completed();
                });

            await run.RunAsync(generation);

            Assert.AreEqual(1, run.Loads.Count, "A run makes one whole-project load.");
            NeoProjectClient loaded = run.Loads[0];
            CollectionAssert.AreEqual(
                new[] { FirstHero, SecondHero },
                handled.Select(task => task.OwnerValueId));
            AssertEachTaskReadTheRunsLiveProject(handled, loaded);
            run.AssertDisposedBeforePreviewRefresh(loaded);
            var persisted = run.Persistence.Load()!;
            Assert.That(
                persisted.Tasks,
                Has.All.Property("State").EqualTo(NeoPostSynchronizeTaskState.Succeeded));
            Assert.That(persisted.Tasks, Has.All.Property("Attempt").EqualTo(1));
        }

        [Test]
        public async Task GeneratedCSharpExport_ResumedRunGivesTheRemainingTaskItsOneLoad()
        {
            var run = new RunHarness();
            var generation = run.Schedule();
            string? atReload = null;
            using (NeoPostSynchronizeTaskHandlers.Register(
                       Kind,
                       (context, _) =>
                       {
                           // The compile's domain reload lands while the second
                           // task runs: the editor keeps the persisted state as
                           // it stands now, with the first task succeeded.
                           if (context.OwnerValueId == SecondHero)
                               atReload = run.Persistence.Snapshot;
                           return NeoAwaitable.Completed();
                       }))
            {
                await run.RunAsync(generation);
            }
            Assert.IsNotNull(atReload);
            run.Persistence.Restore(atReload);

            var recovered = run.Persistence.Load()!;
            var afterReload = new RunHarness(run.Persistence);
            afterReload.Coordinator.RecoverInterrupted(recovered);
            Assert.AreEqual(NeoPostSynchronizeGenerationStatus.Pending, recovered.Status);
            Assert.AreEqual(
                NeoPostSynchronizeTaskState.Succeeded,
                recovered.Tasks.Single(task => task.OwnerValueId == FirstHero).State);
            Assert.AreEqual(
                NeoPostSynchronizeTaskState.Pending,
                recovered.Tasks.Single(task => task.OwnerValueId == SecondHero).State);

            var handled = new List<HandledTask>();
            using var registration = NeoPostSynchronizeTaskHandlers.Register(
                Kind,
                (context, _) =>
                {
                    handled.Add(HandledTask.Read(context));
                    return NeoAwaitable.Completed();
                });

            await afterReload.RunAsync(recovered);

            Assert.AreEqual(
                1,
                afterReload.Loads.Count,
                "A resumed run makes one whole-project load.");
            NeoProjectClient loaded = afterReload.Loads[0];
            CollectionAssert.AreEqual(
                new[] { SecondHero },
                handled.Select(task => task.OwnerValueId),
                "Only the task the reload interrupted runs again.");
            Assert.AreEqual(2, handled.Single().Attempt);
            AssertEachTaskReadTheRunsLiveProject(handled, loaded);
            afterReload.AssertDisposedBeforePreviewRefresh(loaded);
            var persisted = run.Persistence.Load()!;
            Assert.That(
                persisted.Tasks,
                Has.All.Property("State").EqualTo(NeoPostSynchronizeTaskState.Succeeded));
            Assert.AreEqual(
                1,
                persisted.Tasks.Single(task => task.OwnerValueId == FirstHero).Attempt);
        }

        [Test]
        public async Task FailedTask_StillDisposesTheRunsProject()
        {
            var run = new RunHarness();
            var generation = run.Schedule();
            using var registration = NeoPostSynchronizeTaskHandlers.Register(
                Kind,
                (_, _) => throw new InvalidOperationException("task exploded"));

            var error = await AssertThrows<InvalidOperationException>(run.RunAsync(generation));

            StringAssert.Contains("task exploded", error.Message);
            Assert.AreEqual(1, run.Loads.Count);
            Assert.IsTrue(run.Loads[0].Client.IsDisposed);
            Assert.IsFalse(run.PreviewRan);
        }

        [Test]
        public async Task CanceledTask_StillDisposesTheRunsProject()
        {
            var run = new RunHarness();
            var generation = run.Schedule();
            var handlerStarted = new AwaitableCompletionSource();
            var handlerCompletion = new AwaitableCompletionSource();
            using var registration = NeoPostSynchronizeTaskHandlers.Register(
                Kind,
                (_, _) =>
                {
                    handlerStarted.TrySetResult();
                    return handlerCompletion.Awaitable;
                });
            using var cancellation = new CancellationTokenSource();

            Task running = Observe(run.RunAsync(generation, cancellation.Token));
            await handlerStarted.Awaitable;
            Assert.AreEqual(1, run.Loads.Count);
            Assert.IsFalse(run.Loads[0].Client.IsDisposed, "The task is still running.");
            cancellation.Cancel();
            handlerCompletion.SetResult();

            await AssertThrows<OperationCanceledException>(running);
            Assert.IsTrue(run.Loads[0].Client.IsDisposed);
            Assert.IsFalse(run.PreviewRan);
        }

        private static void AssertEachTaskReadTheRunsLiveProject(
            IReadOnlyList<HandledTask> handled,
            NeoProjectClient loaded)
        {
            JObject values = (JObject)JObject.Parse(
                File.ReadAllText(NeoPostSynchronizeTestProject.CorpusPath))["values"]!;
            foreach (var task in handled)
            {
                Assert.AreSame(loaded, task.Project, $"{task.OwnerValueId} got another project.");
                Assert.IsFalse(
                    task.WasDisposed,
                    $"{task.OwnerValueId} got a disposed project.");
                Assert.IsTrue(
                    task.WasLiveInstance,
                    $"{task.OwnerValueId}'s project was not the live generated instance.");
                // The project holds the export's data: the hero's name as the
                // export's own rows give it.
                string nameRow = (string)values[task.OwnerValueId]!["value"]!["Name"]!;
                Assert.AreEqual((string)values[nameRow]!["value"]!, task.HeroName);
            }
        }

        private static async Task Observe(Awaitable awaitable)
        {
            await awaitable;
        }

        private static Task<TException> AssertThrows<TException>(Awaitable awaitable)
            where TException : Exception =>
            AssertThrows<TException>(Observe(awaitable));

        private static async Task<TException> AssertThrows<TException>(Task task)
            where TException : Exception
        {
            try
            {
                await task;
            }
            catch (TException exception)
            {
                return exception;
            }
            Assert.Fail($"Expected {typeof(TException).Name}.");
            throw new InvalidOperationException("Unreachable.");
        }

        private sealed class HandledTask
        {
            private HandledTask(
                string ownerValueId,
                int attempt,
                NeoProjectClient project,
                bool wasDisposed,
                bool wasLiveInstance,
                string? heroName)
            {
                OwnerValueId = ownerValueId;
                Attempt = attempt;
                Project = project;
                WasDisposed = wasDisposed;
                WasLiveInstance = wasLiveInstance;
                HeroName = heroName;
            }

            internal string OwnerValueId
            {
                get;
            }
            internal int Attempt
            {
                get;
            }
            internal NeoProjectClient Project
            {
                get;
            }
            internal bool WasDisposed
            {
                get;
            }
            internal bool WasLiveInstance
            {
                get;
            }
            internal string? HeroName
            {
                get;
            }

            internal static HandledTask Read(NeoPostSynchronizeTaskContext context)
            {
                bool disposed = context.Project.Client.IsDisposed;
                return new HandledTask(
                    context.OwnerValueId,
                    context.Attempt,
                    context.Project,
                    disposed,
                    ReferenceEquals(Assets.Scripts.Neo.TestProjectNeo.Instance, context.Project),
                    disposed
                        ? null
                        : (context.Project.ResolveValue(context.OwnerValueId)
                            as Assets.Scripts.Neo.Hero)?.Name);
            }
        }

        /// <summary>
        /// The processor's run over the test export, as <c>TryRunPending</c>
        /// starts it: the source's parse through the processor's awaited read,
        /// then the run, with its persistence in memory, each whole-project
        /// load counted and a preview refresh that records what it saw.
        /// </summary>
        private sealed class RunHarness
        {
            private readonly NeoPostSynchronizeCompletionPipeline pipeline;
            private bool previewSawDisposedProject;

            internal RunHarness(NeoPostSynchronizeMemoryPersistence? persistence = null)
            {
                Persistence = persistence ?? new NeoPostSynchronizeMemoryPersistence();
                Coordinator = new NeoPostSynchronizeTaskCoordinator(Persistence);
                pipeline = new NeoPostSynchronizeCompletionPipeline(
                    Persistence,
                    Coordinator,
                    (_, _, _) =>
                    {
                        PreviewRan = true;
                        previewSawDisposedProject =
                            Loads.Count == 1 && Loads[0].Client.IsDisposed;
                        return NeoAwaitable.Completed();
                    });
            }

            internal NeoPostSynchronizeMemoryPersistence Persistence
            {
                get;
            }
            internal NeoPostSynchronizeTaskCoordinator Coordinator
            {
                get;
            }
            internal List<NeoProjectClient> Loads { get; } = new();
            internal int LoadsStarted
            {
                get; private set;
            }
            internal bool PreviewRan
            {
                get; private set;
            }

            internal NeoPostSynchronizeGenerationState Schedule()
            {
                var generation = new NeoPostSynchronizeGenerationState
                {
                    GenerationId = Guid.NewGuid().ToString("N"),
                    ProjectId = "p-1",
                    VersionId = "version",
                    ProjectJsonPath = NeoPostSynchronizeTestProject.CorpusPath,
                    AssetDatabasePath = "",
                    GeneratedNamespace = NeoPostSynchronizeTestProject.GeneratedNamespace,
                    Status = NeoPostSynchronizeGenerationStatus.Pending,
                };
                Persistence.Save(generation);
                return generation;
            }

            internal async Awaitable RunAsync(
                NeoPostSynchronizeGenerationState generation,
                CancellationToken cancellationToken = default,
                Func<NeoJsonProjectDataSource, ProjectData>? parse = null)
            {
                var source = NeoPostSynchronizeTestProject.Source();
                ProjectData projectData = await NeoComposePostSynchronizeProcessor.ParseProjectDataAsync(
                    parse == null ? source.ReadProjectData : () => parse(source),
                    cancellationToken);
                generation.Status = NeoPostSynchronizeGenerationStatus.Running;
                Persistence.Save(generation);
                await NeoComposePostSynchronizeProcessor.RunAsync(
                    generation,
                    source,
                    projectData,
                    typeof(Assets.Scripts.Neo.TestProjectNeo),
                    Coordinator,
                    pipeline,
                    LoadAsync,
                    cancellationToken);
            }

            internal void AssertDisposedBeforePreviewRefresh(NeoProjectClient loaded)
            {
                Assert.IsTrue(PreviewRan, "The preview refresh did not run.");
                Assert.IsTrue(
                    previewSawDisposedProject,
                    "The run's project was still live at the preview refresh.");
                Assert.IsTrue(loaded.Client.IsDisposed);
            }

            private async Awaitable<NeoProjectClient> LoadAsync(
                Type generatedProjectType,
                NeoProjectStore store,
                string assetDatabasePath,
                CancellationToken cancellationToken)
            {
                LoadsStarted++;
                NeoProjectClient project =
                    await NeoComposePostSynchronizeProcessor.LoadGeneratedProjectAsync(
                        generatedProjectType,
                        store,
                        assetDatabasePath,
                        cancellationToken);
                Loads.Add(project);
                return project;
            }
        }
    }
}
