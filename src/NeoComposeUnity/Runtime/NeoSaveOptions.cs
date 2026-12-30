// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

namespace NeoCompose.Runtime
{
    /// <summary>The authored address of a single tile before rectangle compaction.</summary>
    [Newtonsoft.Json.JsonObject(Newtonsoft.Json.MemberSerialization.OptIn)]
    public sealed class NeoTileSaveLocation
    {
        [Newtonsoft.Json.JsonProperty] internal readonly string? list;
        [Newtonsoft.Json.JsonProperty] internal readonly int x;
        [Newtonsoft.Json.JsonProperty] internal readonly int y;

        [Newtonsoft.Json.JsonConstructor]
        private NeoTileSaveLocation(string? list, int x, int y)
        {
            this.list = list;
            this.x = x;
            this.y = y;
        }

        public NeoTileSaveLocation(string tilesListId, UnityEngine.Vector2Int localCell)
            : this(tilesListId ?? throw new System.ArgumentNullException(nameof(tilesListId)), localCell.x, localCell.y)
        {
        }

        /// <summary>The previous export identifies this tile as deliberately deleted.</summary>
        public static NeoTileSaveLocation Deleted { get; } = new(null, 0, 0);
    }

    public sealed class NeoSaveOptions
    {
        /// <summary>
        /// Look up a retired placement id in the previous export. Return its Tiles list and
        /// link-local Cell, NeoTileSaveLocation.Deleted for a known deletion, or null if unknown.
        /// Old removal markers have no type, so ignore unknown ids, including non-tile removals.
        /// </summary>
        public System.Func<string, NeoTileSaveLocation?>? ResolveLegacyTile
        {
            get; set;
        }

        /// <summary>Soft budget for replay and initial scripts, checked between operations.</summary>
        public double MaxInitializationMillisecondsPerFrame { get; set; } = 8;

        internal double InitializationBudget =>
            MaxInitializationMillisecondsPerFrame > 0 ? MaxInitializationMillisecondsPerFrame : 8;

        /// <summary>Parse world partitions ahead of root construction during async loading.
        /// Leave off for games that only use a subset of their maps in a session.</summary>
        public bool PreloadWorldPartitions
        {
            get; set;
        }

        public bool DiagnosticsEnabled { get; set; } = true;
        public NeoClient.BuildSaveName? BuildSaveName
        {
            get; set;
        }

        /// <summary>
        /// Live save sessions (<c>specs/live-save-sessions.md</c>): when a
        /// realtime provider is registered, each play session forks the save's
        /// head into one live snapshot and streams throttled per-key patches
        /// into it, instead of appending a snapshot per save. Inbound live
        /// edits (e.g. from the web tool) auto-apply inside the client (it
        /// subscribes to <see cref="INeoLiveContentSource"/> itself), raising
        /// typed change events with
        /// <see cref="NeoChangeSource.External"/>. Set false to
        /// keep classic snapshot-per-commit behavior even while realtime is
        /// connected. Without a realtime provider this flag has no effect.
        /// </summary>
        public bool LiveSessionsEnabled { get; set; } = true;
    }
}
