// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.IO;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using NeoCompose.Unity.Editor;
using Newtonsoft.Json;
using UnityEngine;

namespace NeoCompose.Tests
{
    /// <summary>
    /// The post-sync generation state the editor keeps in <c>SessionState</c>,
    /// kept here as the same JSON, so a test can read what a domain reload
    /// would find.
    /// </summary>
    internal sealed class NeoPostSynchronizeMemoryPersistence
        : INeoPostSynchronizeTaskPersistence
    {
        private string? serialized;

        internal bool WasCleared
        {
            get; private set;
        }

        /// <summary>The persisted JSON as it stands, to restore after a simulated reload.</summary>
        internal string? Snapshot => serialized;

        public NeoPostSynchronizeGenerationState? Load() =>
            string.IsNullOrEmpty(serialized)
                ? null
                : JsonConvert.DeserializeObject<NeoPostSynchronizeGenerationState>(
                    serialized!);

        public void Save(NeoPostSynchronizeGenerationState state)
        {
            serialized = JsonConvert.SerializeObject(state);
        }

        public void Clear()
        {
            WasCleared = true;
            serialized = null;
        }

        internal void Restore(string? snapshot)
        {
            serialized = snapshot;
        }
    }

    /// <summary>
    /// The test export (<c>synth-example.json</c>) and its generated project,
    /// <see cref="Assets.Scripts.Neo.TestProjectNeo"/>, loaded the way the
    /// post-sync run loads a project.
    /// </summary>
    internal static class NeoPostSynchronizeTestProject
    {
        internal const string CorpusPath =
            "Packages/com.ryanbliss.neocompose/Tests/synth-example.json";
        internal const string GeneratedNamespace = "Assets.Scripts.Neo";

        internal static NeoJsonProjectDataSource Source() =>
            NeoTestExport.Source(File.ReadAllText(CorpusPath));

        internal static Awaitable<NeoProjectClient> LoadAsync() =>
            NeoComposePostSynchronizeProcessor.LoadGeneratedProjectAsync(
                typeof(Assets.Scripts.Neo.TestProjectNeo),
                new NeoProjectStore(
                    dataSource: Source(),
                    localStore: new NeoInMemoryLocalSaveStore(),
                    loadUserFile: false),
                "");
    }
}
