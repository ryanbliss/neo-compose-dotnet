// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using NeoCompose.Runtime;

namespace NeoCompose.Unity.Editor
{
    /// <summary>
    /// The SDK's post-synchronize work, for a game or tool that drives it: the
    /// project export an ingest schedules it over, scheduling it, and the
    /// status of the generation it persists across domain reloads.
    /// </summary>
    public static class NeoComposePostSynchronize
    {
        /// <summary>The project export the ingest schedules post-synchronize work over.</summary>
        public static string ProjectJsonPath(NeoComposeConfig config) =>
            NeoComposePathUtility.CombineAssetPath(
                config.projectJsonDirectory,
                NeoComposeEditorDefaults.ProjectJsonFileName);

        /// <summary>
        /// Replaces any pending generation with one over
        /// <paramref name="projectJsonPath"/>, run once the editor is idle.
        /// </summary>
        public static void Schedule(NeoComposeConfig config, string projectJsonPath) =>
            NeoComposePostSynchronizeProcessor.Schedule(config, projectJsonPath);

        /// <summary>
        /// The persisted generation's status, which survives the domain reload
        /// an ingest causes, or null when none is pending: a generation is
        /// cleared once its run succeeds and stays, failed, until the next
        /// <see cref="Schedule"/>.
        /// </summary>
        public static Generation? Current =>
            NeoComposePostSynchronizeProcessor.PersistedGeneration is { } state
                ? new Generation(state)
                : null;

        /// <summary>One scheduled generation's status.</summary>
        public sealed class Generation
        {
            internal Generation(NeoPostSynchronizeGenerationState state)
            {
                Status = state.Status.ToString();
                Failed = state.Status == NeoPostSynchronizeGenerationStatus.Failed;
                Error = state.Error;
            }

            /// <summary><c>Pending</c>, <c>Running</c> or <c>Failed</c>.</summary>
            public string Status
            {
                get;
            }

            /// <summary>Whether the run failed; it does not run again until rescheduled.</summary>
            public bool Failed
            {
                get;
            }

            /// <summary>The failure's message, or null.</summary>
            public string? Error
            {
                get;
            }
        }
    }
}
