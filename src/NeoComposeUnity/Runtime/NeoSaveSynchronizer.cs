// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NeoCompose.Runtime
{
    /// <summary>
    /// Synchronizes one active save file across the local store and (when present)
    /// the cloud, and is the <see cref="INeoSaveLoader"/> the generated client
    /// consumes. Created by <see cref="NeoProjectStore"/> so it shares the
    /// <see cref="InternalProjectStore"/> with the browse list.
    /// </summary>
    /// <remarks>
    /// File-only loads read and validate on a worker. Cloud sync matches by id,
    /// compares the snapshot id and record revision, raises
    /// <see cref="OnConflict"/> on divergence (throwing when unhandled), runs
    /// <c>TryDeserialize</c> and raises <see cref="OnMigrationRequired"/> when the
    /// values can't be read, and raises <see cref="OnSelectedSaveRequiringClone"/>
    /// for a cross-channel save. Commit writes the local store first, then the
    /// cloud; a cloud conflict is resolved through <see cref="OnConflict"/>
    /// (keep-local writes a new head — never a destructive overwrite). A successful
    /// cloud commit is required vs. best-effort per
    /// <see cref="InternalProjectStore.RequireCloudCommit"/> (default best-effort).
    /// </remarks>
    public sealed partial class NeoSaveSynchronizer : INeoSaveLoader, INeoLiveContentSource, IDisposable
    {
        // A user synchronizer binds to its store's core once the schema loads.
        private InternalProjectStore core;
        private readonly bool isNewDraft;
        private readonly string? draftName;
        private LocalGameSave? active;
        private IDisposable? realtimeHeadSubscription;
        private bool realtimeRevisionApplyRunning;
        private GameSaveSnapshotRevisionSignal? pendingRealtimeRevision;
        private (string snapshotId, Dictionary<string, NeoChangeListenerMap> received,
            Dictionary<string, NeoChangeListenerMap> acknowledged)? pendingListenerAdoption;
        private bool localWritesPending;
        private bool listenerAdoptionRetryScheduled;
        private int listenerAdoptionRetryGeneration;
        private const double InitialListenerAdoptionRetrySeconds = 1;
        private const double MaxListenerAdoptionRetrySeconds = 60;
        private double listenerAdoptionRetrySeconds;
        private readonly List<AwaitableCompletionSource> revisionApplyWaiters = new();

        /// <summary>The active save after a best-effort cloud commit failed:
        /// its values are ahead of the cloud, so it is no sparse baseline.</summary>
        private LocalGameSave? unsyncedActive;

        // --- Live session state (specs/live-save-sessions.md) ---------------
        // One synchronizer instance is one play session of its save.
        private readonly string liveSessionId = Guid.NewGuid().ToString();

        /// <summary>The live snapshot this session forked, or null before the
        /// first successful flush (the fork is lazy) and after the head moves
        /// past it (a newer session froze it).</summary>
        private string? liveSnapshotId;

        /// <summary>The server-acknowledged values map; the per-key diff base
        /// for the next flush. Null until a load/flush establishes it.</summary>
        private JObject? liveBaseline;
        private Dictionary<string, string?> liveStaticBindingBaseline = new();
        private List<NeoStaticConstruction> liveStaticConstructionBaseline = new();
        private Dictionary<string, NeoChangeListenerMap> liveListenerBaseline = new();

        /// <summary>Records generated writes touched since the last capture.</summary>
        private DirtyRecords uncapturedDirty = new();

        /// <summary>Records the staged live content changed since the last
        /// flush, or null when an untracked stage forces a full diff.</summary>
        private DirtyRecords? stagedDirty = new();

        /// <summary>The most recently staged local save; what the next flush
        /// diffs against <see cref="liveBaseline"/>.</summary>
        private LocalGameSave? stagedLive;

        private bool liveFlushLoopRunning;
        private bool liveFlushOperationRunning;
        private readonly List<AwaitableCompletionSource> liveFlushWaiters =
            new List<AwaitableCompletionSource>();
        private bool liveTornDown;
        private double liveLastStagedAt;
        private double liveFirstDirtyAt = -1;
        private Action<NeoRealtimeConnectionState>? liveConnectionHook;

        /// <summary>
        /// The synchronizer's authoritative record of the save's server
        /// identity, updated at load and on every flush adoption. Staged game
        /// content may not carry it (a save created from defaults never saw
        /// it), and the staged object reference can be replaced mid-flush, so
        /// identity lives here rather than on whatever was staged last.
        /// </summary>
        private string? liveKnownServerId;
        private string? liveKnownSnapshotId;
        private long liveKnownSnapshotRevision;
        private double? liveKnownSynchronizedAt;

        // Trailing debounce + max-latency cap on the flush pipeline. Internal
        // so tests can compress time; not public API (decision 9 of the spec).
        internal double LiveDebounceSeconds = 0.5;
        internal double LiveMaxLatencySeconds = 2.0;

        /// <summary>Monotonic clock + delay seams so the flush pipeline is
        /// deterministic under test.</summary>
        internal Func<double> LiveClock = DefaultLiveClock;
        internal Func<double, Awaitable> LiveDelay = DefaultLiveDelay;

        /// <summary>
        /// The value records and static bindings generated writes touched. A
        /// set belongs to the content captured with it, so a commit or flush
        /// settles only the writes it actually carried.
        /// </summary>
        internal sealed class DirtyRecords
        {
            internal readonly Dictionary<string, HashSet<string>?> valueFields =
                new(StringComparer.Ordinal);
            internal readonly HashSet<string> staticBindings =
                new(StringComparer.Ordinal);

            internal readonly Dictionary<string, HashSet<string>> listenerOwners = new(StringComparer.Ordinal);
            internal bool IsEmpty => valueFields.Count == 0 && staticBindings.Count == 0 && listenerOwners.Count == 0;

            internal void MarkListener(string rootId, string ownerId)
            {
                if (!listenerOwners.TryGetValue(rootId, out var owners))
                    listenerOwners[rootId] = owners = new HashSet<string>(StringComparer.Ordinal);
                owners.Add(ownerId);
            }

            internal void MarkValue(string valueId, string? field)
            {
                if (!valueFields.TryGetValue(valueId, out var fields))
                {
                    valueFields[valueId] = field == null
                        ? null
                        : new HashSet<string>(StringComparer.Ordinal) { field };
                    return;
                }
                if (fields == null || field == null)
                {
                    valueFields[valueId] = null;
                    return;
                }
                fields.Add(field);
            }

            internal void MergeFrom(DirtyRecords other)
            {
                foreach (var pair in other.valueFields)
                {
                    if (pair.Value == null)
                    {
                        MarkValue(pair.Key, null);
                        continue;
                    }
                    foreach (var field in pair.Value)
                    {
                        MarkValue(pair.Key, field);
                    }
                }
                staticBindings.UnionWith(other.staticBindings);
                foreach (var root in other.listenerOwners)
                    foreach (var owner in root.Value)
                        MarkListener(root.Key, owner);
            }
        }

        internal void MarkDirtyValue(string valueId, string? field)
        {
            if (string.IsNullOrEmpty(valueId))
                return;
            if (field != "value" && field != "mark")
                field = null;
            uncapturedDirty.MarkValue(valueId, field);
        }

        internal void MarkDirtyListener(string rootId, string ownerId) =>
            uncapturedDirty.MarkListener(rootId, ownerId);

        internal void MarkDirtyStaticBinding(string memberId)
        {
            if (!string.IsNullOrEmpty(memberId))
                uncapturedDirty.staticBindings.Add(memberId);
        }

        /// <summary>Hands the marks recorded so far to the content being
        /// captured now; later writes mark a fresh set.</summary>
        internal DirtyRecords TakeDirtyRecords()
        {
            var taken = uncapturedDirty;
            uncapturedDirty = new DirtyRecords();
            // An empty set diffs the whole file.
            return fullDiffPending ? new DirtyRecords() : taken;
        }

        /// <summary>Returns marks whose content did not reach the cloud, so
        /// the next capture carries them again.</summary>
        internal void RestoreDirtyRecords(DirtyRecords dirty) =>
            uncapturedDirty.MergeFrom(dirty);

        internal IReadOnlyDictionary<string, HashSet<string>>? ListenerOwnersForCapture(DirtyRecords? dirty)
        {
            if (dirty is null || dirty.IsEmpty)
                return null;
            if (!LiveModeEnabled || liveFirstDirtyAt < 0)
                return dirty.listenerOwners;
            if (stagedDirty is null)
                return null;
            var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var root in stagedDirty.listenerOwners)
                result[root.Key] = new HashSet<string>(root.Value, StringComparer.Ordinal);
            foreach (var root in dirty.listenerOwners)
            {
                if (result.TryGetValue(root.Key, out var owners))
                    owners.UnionWith(root.Value);
                else
                    result[root.Key] = new HashSet<string>(root.Value, StringComparer.Ordinal);
            }
            return result;
        }

        private void SettleStagedDirty() => stagedDirty = new DirtyRecords();

        internal NeoSaveSynchronizer(
            InternalProjectStore core,
            string customId,
            bool isNewDraft,
            string? draftName = null)
        {
            this.core = core ?? throw new ArgumentNullException(nameof(core));
            if (string.IsNullOrWhiteSpace(customId))
            {
                throw new ArgumentException("Save customId cannot be empty.", nameof(customId));
            }

            CustomId = customId;
            this.isNewDraft = isNewDraft;
            this.draftName = draftName;
            State = isNewDraft ? NeoSaveSynchronizerState.Ready : NeoSaveSynchronizerState.Idle;
        }

        /// <summary>The kind of file this synchronizes: a save, or the user file (P104 §4.4).</summary>
        public NeoSaveFileKind Kind
        {
            get;
        }

        public string CustomId
        {
            get; private set;
        }

        public NeoSaveSynchronizerState State
        {
            get; private set;
        }

        public ProjectData Schema => core.Schema;

        /// <summary>The cloud save transport backing this synchronizer, or null when local-only.</summary>
        public INeoApiClient? ApiClient => core.ApiClient;

        /// <summary>The runtime authentication backing cloud sync, or null when local-only.</summary>
        public NeoAuthentication? Authentication => core.Authentication;

        /// <summary>The active save's current local representation, or null before load.</summary>
        public LocalGameSave? ActiveSave => active;

        public event Action<LocalGameSave>? OnLoaded;
        public event Action<LocalGameSave>? OnCommitSuccess;
        public event Action<Exception>? OnCommitError;
        public event Action<NeoSaveConflict, NeoSaveConflictContinuation>? OnConflict;
        public event Action<NeoSaveMigration, NeoSaveMigrationContinuation>? OnMigrationRequired;
        public event Action<NeoCloneRequest, NeoCloneContinuation>? OnSelectedSaveRequiringClone;
        public event Action<string>? OnSnapshotArchived;
        public event Action<string>? OnSaveArchived;

        /// <summary>
        /// Raised (opt-in) when a realtime push shows the cloud head diverging
        /// from the active local state — another device committed mid-session.
        /// Never auto-applies and never triggers <see cref="OnConflict"/> on its
        /// own; the existing conflict flow still runs only at load/commit time.
        /// </summary>
        public event Action<RemoteGameSave>? OnRemoteHeadChanged;

        /// <summary>
        /// Raised while a live session is active and a co-editor (e.g. the web
        /// tool) patched this session's live snapshot: the remote values were
        /// merged into the active save — locally dirty keys win until they
        /// flush — and the merged, serialized content is delivered. The
        /// running <see cref="NeoClient"/> subscribes to this itself (via
        /// <see cref="INeoLiveContentSource"/>) and re-applies the content,
        /// raising typed change events with
        /// <see cref="NeoChangeSource.External"/> — games don't wire it up.
        /// This session's own flushes echoing back never raise it.
        /// </summary>
        public event Action<string>? OnLiveContentChanged;

        public async Awaitable<string?> LoadSaveContentAsync()
        {
            if (Kind == NeoSaveFileKind.User)
                return await LoadUserContentAsync(QueryUserFileAsync(core.ApiClient, core.Authentication, core.TargetReleaseChannelId));
            // A from-scratch draft has nothing to load; the client builds defaults.
            if (isNewDraft && active == null)
            {
                State = NeoSaveSynchronizerState.Ready;
                return null;
            }

            State = NeoSaveSynchronizerState.Loading;
            try
            {
                RemoteGameSave? remote = null;
                string? content;
                LocalGameSave? loaded;
                if (!core.CloudEnabled && core.LocalStore is NeoFileLocalSaveStore files)
                {
                    // Keep the original JSON and the parsed envelope together until activation.
                    var local = await ReadLocalFileAsync(files, CustomId);
                    content = local.content;
                    loaded = local.save;
                    if (loaded != null && local.needsMigration)
                    {
                        content = await MigrateAsync(loaded);
                        loaded = null;
                    }
                }
                else
                {
                    var localContent = await LoadLocalAsync();
                    remote = await ResolveRemoteForLoadAsync();
                    LocalGameSaveLoader.TryLoad(localContent, out var local);
                    var resolved = await ResolveContentAsync(local, remote);
                    content = resolved == null ? null : await ApplyMigrationIfNeededAsync(resolved);
                    loaded = null;
                }

                if (content == null)
                {
                    State = NeoSaveSynchronizerState.Idle;
                    return null;
                }

                if (loaded == null && !LocalGameSaveLoader.TryLoad(content, out loaded))
                {
                    throw new InvalidOperationException(
                        $"Resolved save content for \"{CustomId}\" could not be parsed.");
                }

                if (remote != null
                    && loaded.snapshotId == remote.snapshotId
                    && loaded.snapshotRevision == remote.snapshotRevision)
                {
                    // Remote record caches are client-only and intentionally do
                    // not serialize on RemoteGameSave. Reattach the materialized
                    // cache after the opaque local artifact round-trip.
                    loaded.recordCache = remote.recordCache;
                    loaded.liveSessionId = remote.liveSessionId;
                }

                active = loaded;
                uncapturedDirty = new DirtyRecords();
                SettleStagedDirty();
                State = NeoSaveSynchronizerState.Ready;
                ResetLiveSessionBasis(loaded);
                AttachRealtimeHead();
                OnLoaded?.Invoke(loaded);
                return content;
            }
            catch
            {
                State = NeoSaveSynchronizerState.Error;
                throw;
            }
        }

        public Awaitable CommitSaveContentAsync(string content, bool replaceSnapshot) =>
            CommitSaveContentAsync(content, replaceSnapshot, flushLiveImmediately: false);

        internal Awaitable CommitSaveContentAsync(
            string content,
            bool replaceSnapshot,
            bool flushLiveImmediately)
        {
            if (string.IsNullOrWhiteSpace(content))
            {
                throw new ArgumentException("Save content cannot be empty.", nameof(content));
            }
            return CommitSaveContentAsync(
                content,
                LocalGameSaveLoader.Load(content),
                replaceSnapshot,
                flushLiveImmediately,
                dirty: null);
        }

        /// <summary>
        /// Commits <paramref name="content"/>, whose parsed form the caller
        /// already holds as <paramref name="local"/>. <paramref name="dirty"/>
        /// holds the records writes touched up to the capture, or null to
        /// diff the whole save.
        /// </summary>
        internal void PrepareSaveIdentity(ProjectSaveData save)
        {
            if (string.IsNullOrEmpty(save.customId))
                save.customId = CustomId;
            if (string.IsNullOrEmpty(save.releaseChannelId))
                save.releaseChannelId = core.TargetReleaseChannelId;
            save.name = ResolveSaveName(save.name);
        }

        internal async Awaitable CommitSaveContentAsync(
            string content,
            LocalGameSave local,
            bool replaceSnapshot,
            bool flushLiveImmediately,
            DirtyRecords? dirty,
            bool skipUnchangedSnapshot = false)
        {
            if (string.IsNullOrEmpty(local.customId))
                local.customId = CustomId;
            if (string.IsNullOrEmpty(local.releaseChannelId))
                local.releaseChannelId = core.TargetReleaseChannelId;
            local.name = ResolveSaveName(local.name);

            // Live sessions: the local store is still written immediately
            // (offline durability unchanged) but the cloud append is replaced
            // by the throttled patch pipeline. `replaceSnapshot` is moot here —
            // the live snapshot IS the in-place target.
            if (LiveModeEnabled)
            {
                await StageLiveCommitAsync(content, local, flushLiveImmediately, dirty);
                return;
            }

            State = NeoSaveSynchronizerState.Committing;
            try
            {
                // The local write never depends on the network, so the cloud
                // commit runs alongside it rather than after it.
                var localWrite = CommitLocalAsync(content);
                RemoteGameSave? committedRemote = null;
                if (core.CloudEnabled)
                {
                    try
                    {
                        committedRemote = await CommitToCloudAsync(
                            local,
                            replaceSnapshot,
                            dirty: dirty,
                            skipUnchangedSnapshot: skipUnchangedSnapshot);
                    }
                    catch
                    {
                        await localWrite;
                        throw;
                    }
                    if (committedRemote == null && dirty != null)
                        RestoreDirtyRecords(dirty);
                }

                // Record the commit before the local write settles, so nothing
                // reads the previous save across that wait.
                active = committedRemote != null
                    ? LocalGameSave.FromRemote(committedRemote)
                    : local;
                unsyncedActive = core.CloudEnabled && committedRemote == null ? active : null;
                if (committedRemote != null || !core.CloudEnabled)
                    fullDiffPending = false;
                if (Kind == NeoSaveFileKind.Save)
                    core.RecordSavedFile(active, committedRemote);
                await localWrite;

                if (committedRemote != null)
                {
                    // Re-stamp the local file with the server identity so a later
                    // load sees the synchronized snapshot revision.
                    var restamped = active;
                    string restampedContent = await SerializeOnWorkerAsync(restamped);
                    if (ReferenceEquals(active, restamped))
                        await CommitLocalAsync(restampedContent);
                    // A brand-new save skipped the load path (and with it
                    // AttachRealtimeHead); attach now that the save exists so
                    // OnRemoteHeadChanged works for created saves too.
                    if (realtimeHeadSubscription == null)
                    {
                        AttachRealtimeHead();
                    }
                }

                State = NeoSaveSynchronizerState.Ready;
                OnCommitSuccess?.Invoke(active);
            }
            catch (Exception)
            {
                State = NeoSaveSynchronizerState.Error;
                throw;
            }
        }

        /// <summary>
        /// Commit transport selection: the realtime provider when connected,
        /// otherwise REST. A provider failure (the socket can die between the
        /// <see cref="INeoRealtimeProvider.CanCommit"/> check and the call) falls
        /// back to one REST attempt so a flaky socket never costs a save.
        /// </summary>
        private async Awaitable<NeoCommitResult> CommitTransportAsync(
            NeoSaveCommitRequest request,
            bool replaceSnapshot,
            GameSaveRecordCache? reusableCache = null)
        {
            var realtime = core.RealtimeProvider;
            if (realtime != null && realtime.CanCommit)
            {
                NeoCommitResult realtimeResult;
                try
                {
                    realtimeResult = await realtime.CommitAsync(request, replaceSnapshot);
                }
                catch (Exception exception)
                {
                    Debug.LogWarning(
                        $"[NeoCompose] Realtime commit for save \"{CustomId}\" failed; retrying " +
                        $"over REST. {exception.GetType().Name}: {exception.Message}");
                    var fallback = await core.ApiClient!.CommitAsync(
                        request, replaceSnapshot);
                    return await HydrateRealtimeCommitResultAsync(
                        fallback, reusableCache);
                }

                // Convex mutation results intentionally carry head metadata only.
                // Materialize record content through the bounded REST reads before
                // any caller persists or presents the result. Keep this outside the
                // mutation catch: a failed read must never repeat an accepted write.
                return await HydrateRealtimeCommitResultAsync(
                    realtimeResult, reusableCache);
            }

            var rest = await core.ApiClient!.CommitAsync(request, replaceSnapshot);
            return await HydrateRealtimeCommitResultAsync(rest, reusableCache);
        }

        private async Awaitable<NeoCommitResult> HydrateRealtimeCommitResultAsync(
            NeoCommitResult result,
            GameSaveRecordCache? reusableCache)
        {
            if (result.IsTransitioning)
            {
                var customId = result.CustomId
                    ?? throw new InvalidOperationException(
                        "Neo Compose save transition omitted its save id.");
                var targetSnapshotId = result.TargetSnapshotId
                    ?? throw new InvalidOperationException(
                        "Neo Compose save transition omitted its snapshot id.");
                var ready = await core.WaitForSaveTransitionReadyAsync(
                    customId, targetSnapshotId);
                return NeoCommitResult.Committed(ready);
            }

            var save = result.IsConflict ? result.ServerHead! : result.CommittedSave!;
            if (save.recordCache.snapshotId == save.snapshotId
                && save.recordCache.snapshotRevision == save.snapshotRevision)
            {
                return result;
            }

            await NeoGameSaveRecordSync.LoadManifestAsync(
                core.ApiClient!,
                CustomId,
                save,
                CloneRecordStateCache(reusableCache));
            return result;
        }

        private static GameSaveRecordCache CloneRecordStateCache(
            GameSaveRecordCache? source)
        {
            var clone = new GameSaveRecordCache();
            if (source == null)
                return clone;
            foreach (var cached in source.states)
            {
                clone.states[cached.Key] = cached.Value;
            }
            return clone;
        }

        /// <summary>
        /// Cloud commit path: send the local edit; resolve a 409 through
        /// <see cref="OnConflict"/>. Returns the committed remote head, or null when
        /// a best-effort cloud commit failed (the local commit still stands).
        /// </summary>
        private async Awaitable<RemoteGameSave?> CommitToCloudAsync(
            LocalGameSave local,
            bool replaceSnapshot,
            string? createAsLiveSessionId = null,
            DirtyRecords? dirty = null,
            bool skipUnchangedSnapshot = false)
        {
            NeoCommitResult result;
            bool adopted = false;
            try
            {
                try
                {
                    result = await CommitHeadAsync(
                        local, replaceSnapshot, createAsLiveSessionId, dirty, skipUnchangedSnapshot);
                }
                catch (NeoUserFileExistsException exists) when (Kind == NeoSaveFileKind.User)
                {
                    // Another device created this channel's user file first.
                    // Adopt it and meet its head as a conflict (P104 §5.2).
                    CustomId = exists.Existing.id;
                    local.customId = CustomId;
                    result = NeoCommitResult.Conflict(await core.ApiClient!.GetSaveAsync(CustomId));
                    adopted = true;
                }
            }
            catch (Exception ex)
            {
                if (createAsLiveSessionId != null && IsTerminalLiveFlushFailure(ex))
                {
                    throw;
                }

                if (Kind == NeoSaveFileKind.User && ex is NeoComposeNotFoundException)
                    DropUserFileIfGone();
                OnCommitError?.Invoke(ex);
                if (core.RequireCloudCommit)
                    throw;
                // Best-effort: the local commit stands, but a cloud failure that
                // leaves no trace is undebuggable — the save silently stays
                // local-only forever. Surface why so it can be fixed (expired
                // session, missing scope, backend unreachable, …).
                Debug.LogWarning(
                    $"[NeoCompose] Cloud sync for save \"{CustomId}\" failed; keeping the local " +
                    $"copy (it stays local-only until the next successful commit). " +
                    $"{ex.GetType().Name}: {ex.Message}");
                return null;
            }

            if (!result.IsConflict)
                return result.CommittedSave;

            var serverHead = result.ServerHead!;
            ThrowIfConflictUnresolvable(
                $"Save \"{CustomId}\" conflicts with a newer cloud head and no OnConflict " +
                "resolver is attached. Cloud sync requires a conflict resolver.");
            var resolution = await ResolveConflictAsync(local, serverHead);
            State = NeoSaveSynchronizerState.Committing;

            if (resolution == NeoSaveConflictResolution.KeepRemote)
            {
                // Adopt the server head locally; the local edit is discarded by the
                // developer's explicit choice (no silent data loss).
                await CommitLocalAsync(JsonConvert.SerializeObject(serverHead));
                if (Kind == NeoSaveFileKind.User)
                    ReplaceUserContentLater(LocalGameSave.FromRemote(serverHead));
                return serverHead;
            }

            // Keep local: write a NEW head on top of the server head — never a
            // destructive overwrite, so neither side's data is lost. An adopted
            // file shares no history with the local copy, so all of it diffs.
            var rebased = await CommitExistingSnapshotAsync(
                local,
                SparseCommitBaseline.FromRemote(serverHead),
                replaceSnapshot: false,
                dirty: adopted ? null : dirty);
            if (rebased.IsConflict)
            {
                throw new NeoSaveConflictUnresolvedException(
                    $"Save \"{CustomId}\" conflicted again while writing a new head; retry the commit.");
            }

            return rebased.CommittedSave;
        }

        /// <summary>Sends <paramref name="local"/> as a create or a new head, without resolving a conflict.</summary>
        private async Awaitable<NeoCommitResult> CommitHeadAsync(
            LocalGameSave local,
            bool replaceSnapshot,
            string? createAsLiveSessionId,
            DirtyRecords? dirty,
            bool skipUnchangedSnapshot)
        {
            var request = BuildCommitRequest(
                local, active?.snapshotId, createAsLiveSessionId);
            var initialChanges = local.IsLocalOnly && request.baseSnapshotId == null
                ? BuildInitialRecordChanges(local)
                : null;
            if (local.IsLocalOnly
                && request.baseSnapshotId == null
                && initialChanges != null
                && initialChanges.Count > 64)
            {
                var committed = await core.CreateSaveInChunksAsync(
                    BuildChunkedCreateRequest(request), initialChanges);
                return NeoCommitResult.Committed(committed);
            }
            if (!local.IsLocalOnly && local.snapshotId != null)
            {
                var baseline = await ResolveSparseCommitBaselineAsync(local);
                return await CommitExistingSnapshotAsync(
                    local, baseline, replaceSnapshot, dirty, skipUnchangedSnapshot);
            }
            return await CommitTransportAsync(
                request, replaceSnapshot, local.recordCache);
        }

        private async Awaitable<SparseCommitBaseline> ResolveSparseCommitBaselineAsync(
            LocalGameSave local)
        {
            if (active != null
                && !ReferenceEquals(active, unsyncedActive)
                && active.snapshotId == local.snapshotId
                && active.snapshotRevision == local.snapshotRevision)
            {
                return SparseCommitBaseline.FromLocal(active);
            }

            var snapshotId = local.snapshotId
                ?? throw new InvalidOperationException(
                    "An existing save commit requires a base snapshot id.");
            var remote = await core.ApiClient!.GetSaveSnapshotAsync(
                CustomId, snapshotId);
            return SparseCommitBaseline.FromRemote(remote);
        }

        private async Awaitable<NeoCommitResult> CommitExistingSnapshotAsync(
            LocalGameSave local,
            SparseCommitBaseline baseline,
            bool replaceSnapshot,
            DirtyRecords? dirty,
            bool skipUnchangedSnapshot = false)
        {
            var staged = AsValuesObject(local.values)
                ?? throw new InvalidOperationException(
                    "Sparse save commits require an object-shaped values overlay.");
            var changes = BuildPendingPatch(
                    baseline.values,
                    staged,
                    baseline.recordCache,
                    baseline.staticBindings,
                    local.staticBindings,
                    dirty, baseline.changeListeners, local.changeListeners, local.listenerEndpoints,
                    baseline.staticConstructions, local.staticConstructions)
                .changes;

            if (skipUnchangedSnapshot && !replaceSnapshot && changes.Count == 0 && baseline.HasSameHeader(local))
                return NeoCommitResult.Committed(baseline.ReuseSnapshot());

            if (replaceSnapshot)
            {
                return await PatchExistingLiveSnapshotAsync(
                    local, baseline, changes);
            }
            if (changes.Count > 64)
            {
                return await core.StageSnapshotInChunksAsync(
                    CustomId,
                    BuildStagedSnapshotRequest(local, baseline),
                    changes);
            }

            var result = await core.ApiClient!.CommitSparseSnapshotAsync(
                CustomId,
                new NeoSparseSnapshotCommitRequest
                {
                    requiredSaveFormatRevision = local.requiredSaveFormatRevision,
                    baseSnapshotId = baseline.snapshotId,
                    baseSnapshotRevision = baseline.snapshotRevision,
                    version = local.version,
                    changes = changes,
                    snapshotName = local.snapshotName,
                    platforms = local.platforms,
                    systems = local.systems,
                    inputDevices = local.inputDevices,
                    updatedAt = local.updatedAt,
                });
            return await HydrateRealtimeCommitResultAsync(
                result, baseline.recordCache);
        }

        private static NeoStagedSnapshotBeginRequest BuildStagedSnapshotRequest(
            LocalGameSave local,
            SparseCommitBaseline baseline,
            string? liveSessionId = null) => new()
            {
                requiredSaveFormatRevision = local.requiredSaveFormatRevision,
                baseSnapshotId = baseline.snapshotId,
                baseSnapshotRevision = baseline.snapshotRevision,
                version = local.version,
                snapshotName = local.snapshotName,
                platforms = local.platforms,
                systems = local.systems,
                inputDevices = local.inputDevices,
                updatedAt = local.updatedAt,
                liveSessionId = liveSessionId,
            };

        private async Awaitable<NeoCommitResult> PatchExistingLiveSnapshotAsync(
            LocalGameSave local,
            SparseCommitBaseline baseline,
            IReadOnlyList<GameSaveRecordChange> changes)
        {
            if (string.IsNullOrEmpty(baseline.liveSessionId))
            {
                throw new InvalidOperationException(
                    "replaceSnapshot requires a mutable live snapshot; the current head " +
                    "is frozen or classic.");
            }
            var realtime = core.RealtimeProvider;
            if (realtime == null || !realtime.CanCommit)
            {
                throw new InvalidOperationException(
                    "replaceSnapshot requires a connected realtime provider.");
            }

            for (var index = 0; index < Math.Max(1, changes.Count); index += 64)
            {
                var count = Math.Min(64, changes.Count - index);
                var patch = new NeoSavePatch
                {
                    changes = new List<GameSaveRecordChange>(count),
                };
                for (int i = 0; i < count; i++)
                    patch.changes.Add(changes[index + i]);
                var patched = await realtime.PatchLiveAsync(new NeoLivePatchRequest
                {
                    requiredSaveFormatRevision = local.requiredSaveFormatRevision,
                    customId = CustomId,
                    snapshotId = baseline.snapshotId,
                    patch = patch,
                    updatedAt = local.updatedAt,
                });
                if (patched.IsConflict || patched.IsStaleTarget)
                {
                    var serverHead = await core.ApiClient!.GetSaveAsync(CustomId);
                    return NeoCommitResult.Conflict(serverHead);
                }
            }

            return NeoCommitResult.Committed(
                await core.ApiClient!.GetSaveAsync(CustomId));
        }

        private sealed class SparseCommitBaseline
        {
            private NeoGameSaveBase source = null!;
            private string? snapshotName;

            public bool HasSameHeader(LocalGameSave save) =>
                (save.snapshotName is null || (snapshotName ?? "") == save.snapshotName)
                && source.requiredSaveFormatRevision == save.requiredSaveFormatRevision
                && SameHeaderField(source.version, save.version)
                && SameHeaderField(source.platforms, save.platforms)
                && SameHeaderField(source.systems, save.systems)
                && SameHeaderField(source.inputDevices, save.inputDevices);

            private static bool SameHeaderField(object? left, object? right) =>
                JToken.DeepEquals(left is null ? JValue.CreateNull() : JToken.FromObject(left),
                    right is null ? JValue.CreateNull() : JToken.FromObject(right));

            public RemoteGameSave ReuseSnapshot()
            {
                if (source is RemoteGameSave remote)
                    return remote;
                var local = (LocalGameSave)source;
                return new RemoteGameSave
                {
                    id = local.customId,
                    serverId = local.serverId!,
                    snapshotId = snapshotId,
                    snapshotRevision = snapshotRevision,
                    snapshotName = snapshotName ?? "",
                    releaseChannelId = local.releaseChannelId,
                    synchronizedAt = local.synchronizedAt ?? 0,
                    liveSessionId = liveSessionId,
                    recordCache = recordCache,
                    requiredSaveFormatRevision = source.requiredSaveFormatRevision,
                    name = source.name,
                    projectId = source.projectId,
                    version = source.version,
                    values = source.values,
                    valuePartitions = source.valuePartitions,
                    staticBindings = source.staticBindings,
                    staticConstructions = source.staticConstructions,
                    changeListeners = source.changeListeners,
                    platforms = source.platforms,
                    systems = source.systems,
                    inputDevices = source.inputDevices,
                    createdAt = source.createdAt,
                    updatedAt = source.updatedAt,
                };
            }
            public string snapshotId = "";
            public long snapshotRevision;
            public JObject values = new();
            public Dictionary<string, string?> staticBindings = new();
            public List<NeoStaticConstruction>? staticConstructions;
            public Dictionary<string, NeoChangeListenerMap> changeListeners = new();
            public GameSaveRecordCache recordCache = new();
            public string? liveSessionId;

            // The baseline is only read, so it shares the save's values; a
            // copy cost ~15 ms of main thread per commit at 2,260 rows.
            public static SparseCommitBaseline FromLocal(LocalGameSave save) => new()
            {
                source = save,
                snapshotName = save.snapshotName,
                snapshotId = save.snapshotId!,
                snapshotRevision = save.snapshotRevision,
                values = AsValuesObject(save.values) ?? new JObject(),
                staticBindings = new Dictionary<string, string?>(save.staticBindings),
                staticConstructions = save.staticConstructions,
                changeListeners = NeoChangeListenerPatches.Copy(save.changeListeners),
                recordCache = save.recordCache,
                liveSessionId = save.liveSessionId,
            };

            public static SparseCommitBaseline FromRemote(RemoteGameSave save) => new()
            {
                source = save,
                snapshotName = save.snapshotName,
                snapshotId = save.snapshotId,
                snapshotRevision = save.snapshotRevision,
                values = AsValuesObject(save.values) ?? new JObject(),
                staticBindings = new Dictionary<string, string?>(save.staticBindings),
                staticConstructions = save.staticConstructions,
                changeListeners = NeoChangeListenerPatches.Copy(save.changeListeners),
                recordCache = save.recordCache,
                liveSessionId = save.liveSessionId,
            };
        }

        // The built-in store reads under its write gate. Keep that read and both JSON
        // checks together on one worker. Custom stores and callbacks can require Unity.
        private static async Awaitable<(string? content, LocalGameSave? save, bool needsMigration)>
            ReadLocalFileAsync(NeoFileLocalSaveStore files, string id)
        {
            await Awaitable.BackgroundThreadAsync();
            try
            {
                string? content = await files.LoadSaveAsync(id);
                if (!LocalGameSaveLoader.TryLoad(content, out var save))
                    return default;
                return (content, save, !save.TryDeserializeValues(out _));
            }
            finally
            {
                await Awaitable.MainThreadAsync();
            }
        }

        /// <summary>
        /// Chooses which content to load when local and cloud both exist: matched
        /// heads or one-sided load straight through; divergent heads raise
        /// <see cref="OnConflict"/>; a cross-channel cloud save raises
        /// <see cref="OnSelectedSaveRequiringClone"/>. Returns the chosen serialized
        /// content, or null when the developer declined (a no-op).
        /// </summary>
        private async Awaitable<string?> ResolveContentAsync(LocalGameSave? local, RemoteGameSave? remote)
        {
            if (remote != null && remote.releaseChannelId != core.TargetReleaseChannelId)
            {
                return await ResolveCloneAsync(remote);
            }

            if (local == null && remote == null)
                return null;
            if (remote == null)
                return JsonConvert.SerializeObject(local);
            if (local == null)
                return JsonConvert.SerializeObject(remote);

            if (local.snapshotId == remote.snapshotId
                && local.snapshotRevision == remote.snapshotRevision)
            {
                // In sync; prefer the cloud head as the authoritative copy.
                return JsonConvert.SerializeObject(remote);
            }

            // A live snapshot patched in place by a co-editor (the web) while
            // this device was away: same snapshot identity and a fully-flushed
            // local copy mean there is nothing local to lose — adopt the cloud
            // copy without a conflict prompt (spec decision 8: "the next game
            // load picks it up"). A dirty local copy still goes through the
            // conflict flow below.
            if (local.liveFlushed
                && local.snapshotId == remote.snapshotId
                && !string.IsNullOrEmpty(remote.liveSessionId))
            {
                return JsonConvert.SerializeObject(remote);
            }

            // Divergent heads.
            ThrowIfConflictUnresolvable(
                $"Local and cloud heads for \"{CustomId}\" diverge and no OnConflict resolver " +
                "is attached. Cloud sync requires a conflict resolver.");
            var resolution = await ResolveConflictAsync(local, remote);

            return resolution == NeoSaveConflictResolution.KeepRemote
                ? JsonConvert.SerializeObject(remote)
                : JsonConvert.SerializeObject(local);
        }

        private async Awaitable<string?> ResolveCloneAsync(RemoteGameSave remote)
        {
            ThrowIfUserFile("cloned");
            if (OnSelectedSaveRequiringClone == null)
            {
                throw new InvalidOperationException(
                    $"Save \"{CustomId}\" is bound to release channel \"{remote.releaseChannelId}\" " +
                    $"but the target is \"{core.TargetReleaseChannelId}\"; attach an " +
                    "OnSelectedSaveRequiringClone handler to clone it before loading.");
            }

            State = NeoSaveSynchronizerState.Resolving;
            var request = new NeoCloneRequest
            {
                snapshotId = remote.snapshotId,
                targetReleaseChannelId = core.TargetReleaseChannelId,
            };
            var continuation = new NeoCloneContinuation();
            OnSelectedSaveRequiringClone.Invoke(request, continuation);
            var decision = await continuation.Completion;
            if (!decision.Approved)
                return null; // no-op.

            var cloned = await core.CloneSaveToReadyAsync(
                CustomId,
                new NeoCloneRequest
                {
                    cloneName = decision.NewName,
                    snapshotId = remote.snapshotId,
                    targetReleaseChannelId = core.TargetReleaseChannelId,
                });

            // The clone is a new save; switch the active id to it.
            CustomId = cloned.id;
            return JsonConvert.SerializeObject(cloned);
        }

        /// <summary>
        /// Runs the migration gate: if the chosen content's values can't be
        /// deserialized, raises <see cref="OnMigrationRequired"/> and either uses
        /// the developer-supplied migrated content or abandons the load (null).
        /// </summary>
        private async Awaitable<string?> ApplyMigrationIfNeededAsync(string content)
        {
            if (!LocalGameSaveLoader.TryLoad(content, out var save))
                return content;
            if (save.TryDeserializeValues(out _))
                return content;

            return await MigrateAsync(save);
        }

        private async Awaitable<string?> MigrateAsync(LocalGameSave save)
        {
            if (OnMigrationRequired == null)
            {
                throw new InvalidOperationException(
                    $"Save \"{CustomId}\" values cannot be read against the current schema and no " +
                    "OnMigrationRequired handler is attached.");
            }

            State = NeoSaveSynchronizerState.Resolving;
            var migration = new NeoSaveMigration(
                CustomId,
                save.values,
                save.staticBindings,
                core.Schema, save.changeListeners);
            var continuation = new NeoSaveMigrationContinuation();
            OnMigrationRequired.Invoke(migration, continuation);
            return await continuation.Completion;
        }

        /// <summary>
        /// (Re)subscribes to the active save's realtime cloud head. A pushed head
        /// primes the store's fresh-remote cache (the next load/commit sees it
        /// without a fetch) and raises <see cref="OnRemoteHeadChanged"/> when it
        /// diverges from the active local state. A no-op without a connected
        /// provider; re-runs on every successful load so a post-clone id switch
        /// follows the new save.
        /// </summary>
        private void AttachRealtimeHead()
        {
            realtimeHeadSubscription?.Dispose();
            realtimeHeadSubscription = null;
            var realtime = core.RealtimeProvider;
            if (realtime == null)
                return;
            realtimeHeadSubscription = realtime.SubscribeSaveRevision(
                CustomId, OnRealtimeRevisionSignal);
            if (liveConnectionHook == null)
            {
                // Reconnects restart the flush loop so offline-composed deltas
                // go out as soon as the transport is back.
                liveConnectionHook = OnLiveConnectionStateChanged;
                realtime.OnConnectionStateChanged += liveConnectionHook;
            }
        }

        /// <summary>
        /// Set by the client while it holds save writes it has not staged yet:
        /// a scheduled auto-commit or a commit still serializing. A revision
        /// merges over the staged content, so applying one earlier would
        /// revert those writes in memory; it waits until they are staged.
        /// </summary>
        internal void SetLocalWritesPending(bool pending)
        {
            localWritesPending = pending;
            if (!pending)
                DrainRealtimeRevisions();
        }

        private void OnRealtimeRevisionSignal(GameSaveSnapshotRevisionSignal signal)
        {
            if (pendingRealtimeRevision == null
                || pendingRealtimeRevision.snapshotId != signal.snapshotId
                || signal.snapshotRevision > pendingRealtimeRevision.snapshotRevision)
            {
                pendingRealtimeRevision = signal;
            }
            DrainRealtimeRevisions();
        }

        private async void DrainRealtimeRevisions()
        {
            if (realtimeRevisionApplyRunning || localWritesPending || liveFlushOperationRunning
                || listenerAdoptionRetryScheduled)
                return;

            realtimeRevisionApplyRunning = true;
            bool retryAdoption = false;
            try
            {
                while ((pendingRealtimeRevision != null || pendingListenerAdoption is not null) && !localWritesPending && !liveFlushOperationRunning)
                {
                    if (pendingListenerAdoption is { } adoption)
                    {
                        if (active is { } current && current.snapshotId == adoption.snapshotId)
                        {
                            var pending = new NeoSavePatch();
                            if (liveFirstDirtyAt >= 0)
                                NeoChangeListenerPatches.AppendChanges(pending, adoption.acknowledged,
                                    current.changeListeners, current.recordCache, stagedDirty?.listenerOwners,
                                    current.listenerEndpoints);
                            var previousListeners = current.changeListeners;
                            var previousBaseline = liveListenerBaseline;
                            try
                            {
                                current.changeListeners = NeoChangeListenerPatches.Copy(adoption.received);
                                await ReconcileHydratedSaveAsync(current, pending, listenersOnly: true);
                            }
                            catch
                            {
                                // A failed local write must not turn remote owners into local edits on retry.
                                current.changeListeners = previousListeners;
                                liveListenerBaseline = previousBaseline;
                                pendingListenerAdoption ??= adoption;
                                throw;
                            }
                        }
                        listenerAdoptionRetrySeconds = 0;
                        if (pendingListenerAdoption is { } queued
                            && ReferenceEquals(queued.received, adoption.received))
                            pendingListenerAdoption = null;
                        continue;
                    }
                    var next = pendingRealtimeRevision;
                    pendingRealtimeRevision = null;
                    await ApplyRealtimeRevisionSignalAsync(next!);
                }
            }
            catch (Exception exception)
            {
                retryAdoption = pendingListenerAdoption is not null;
                if (!retryAdoption || listenerAdoptionRetrySeconds == 0)
                    Debug.LogWarning(
                        $"[NeoCompose] Could not apply realtime save updates for \"{CustomId}\". " +
                        $"{exception.GetType().Name}: {exception.Message}");
                if (retryAdoption)
                    listenerAdoptionRetrySeconds = listenerAdoptionRetrySeconds == 0
                        ? InitialListenerAdoptionRetrySeconds
                        : Math.Min(listenerAdoptionRetrySeconds * 2, MaxListenerAdoptionRetrySeconds);
            }
            finally
            {
                realtimeRevisionApplyRunning = false;
                if (retryAdoption)
                    RetryListenerAdoption();
                var waiters = revisionApplyWaiters.ToArray();
                revisionApplyWaiters.Clear();
                foreach (var waiter in waiters)
                {
                    waiter.TrySetResult();
                }
            }
        }

        private async void RetryListenerAdoption()
        {
            if (listenerAdoptionRetryScheduled || liveTornDown)
                return;
            listenerAdoptionRetryScheduled = true;
            int generation = listenerAdoptionRetryGeneration;
            try
            {
                await LiveDelay(listenerAdoptionRetrySeconds);
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"[NeoCompose] Could not schedule listener adoption retry for \"{CustomId}\". {exception.Message}");
                return;
            }
            finally
            {
                if (generation == listenerAdoptionRetryGeneration)
                    listenerAdoptionRetryScheduled = false;
            }
            if (!liveTornDown && generation == listenerAdoptionRetryGeneration)
                DrainRealtimeRevisions();
        }

        /// <summary>
        /// Holds a commit's capture until a running revision apply settles, so
        /// the commit stages and persists after it. The waiting commit has
        /// already marked writes pending, so the drain stops after this apply.
        /// </summary>
        internal async Awaitable WaitForRevisionApplyAsync()
        {
            while (realtimeRevisionApplyRunning)
            {
                var waiter = new AwaitableCompletionSource();
                revisionApplyWaiters.Add(waiter);
                await waiter.Awaitable;
            }
        }

        private async Awaitable ApplyRealtimeRevisionSignalAsync(
            GameSaveSnapshotRevisionSignal signal)
        {
            var current = active;
            if (current == null)
                return;
            // The feed sends no snapshot once the file is gone.
            if (string.IsNullOrEmpty(signal.snapshotId))
            {
                if (Kind == NeoSaveFileKind.User)
                    DropUserFileIfGone();
                return;
            }
            try
            {
                NeoSaveFormat.RequireSupported(signal.requiredSaveFormatRevision);
                if (signal.snapshotId == current.snapshotId
                    && signal.snapshotRevision <= current.recordCache.snapshotRevision)
                {
                    return;
                }

                if (signal.snapshotId != current.snapshotId || core.ApiClient == null)
                {
                    // GetSaveAsync reads payload-free metadata, then explicitly
                    // assembles the new snapshot through its manifest and state
                    // endpoints. No full legacy save payload is accepted here.
                    var remote = await SafeGetRemoteAsync(CustomId);
                    if (remote == null)
                        return;
                    if (Kind == NeoSaveFileKind.Save)
                        core.RecordRealtimeRemoteHead(remote);
                    if (liveSnapshotId != null && remote.snapshotId != liveSnapshotId)
                    {
                        liveSnapshotId = null;
                    }
                    OnRemoteHeadChanged?.Invoke(remote);
                    return;
                }

                NeoSavePatch? localDirty = null;
                if (LiveModeEnabled
                    && stagedLive != null
                    && liveBaseline != null
                    && liveFirstDirtyAt >= 0)
                {
                    var staged = AsValuesObject(stagedLive.values);
                    if (staged != null)
                    {
                        localDirty = BuildPendingPatch(
                            liveBaseline,
                            staged,
                            current.recordCache,
                            liveStaticBindingBaseline,
                            stagedLive!.staticBindings,
                            stagedDirty, liveListenerBaseline, stagedLive.changeListeners, stagedLive.listenerEndpoints,
                            liveStaticConstructionBaseline, stagedLive.staticConstructions);
                    }
                }

                current.requiredSaveFormatRevision = NeoSaveFormat.Combine(
                    current.requiredSaveFormatRevision, signal.requiredSaveFormatRevision);
                var changed = await NeoGameSaveRecordSync.ApplyDeltaAsync(
                    core.ApiClient, CustomId, current,
                    Math.Max(signal.snapshotRevision, current.snapshotRevision));
                if (!changed)
                    return;
                current.recordCache.requiredSaveFormatRevision = NeoSaveFormat.Combine(current.recordCache.requiredSaveFormatRevision, signal.requiredSaveFormatRevision);

                await ReconcileHydratedSaveAsync(current, localDirty);
            }
            catch (Exception exception)
            {
                Debug.LogWarning(
                    $"[NeoCompose] Could not apply save record delta for \"{CustomId}\". " +
                    $"{exception.GetType().Name}: {exception.Message}");
            }
        }

        private async Awaitable ReconcileHydratedSaveAsync(LocalGameSave current, NeoSavePatch? localDirty, bool listenersOnly = false)
        {
            var serverValues = AsValuesObject(current.values);
            if (!listenersOnly)
            {
                liveStaticBindingBaseline = new Dictionary<string, string?>(current.staticBindings);
                liveStaticConstructionBaseline = CopyConstructions(current.staticConstructions);
                if (serverValues is not null)
                    liveBaseline = await CloneOnWorkerAsync(serverValues);
            }
            liveListenerBaseline = NeoChangeListenerPatches.Copy(current.changeListeners);
            if (localDirty is not null && serverValues is not null)
            {
                NeoChangeListenerPatches.Apply(liveListenerBaseline, localDirty, expected: true);
                var constructions = CopyConstructions(current.staticConstructions);
                ApplyLocalChanges(serverValues, current.staticBindings, localDirty, current.changeListeners ??= new(), constructions);
                current.staticConstructions = constructions.Count == 0 ? null : constructions;
                current.values = new NeoSaveValues(serverValues);
            }
            if (current.changeListeners?.Count == 0)
                current.changeListeners = null;
            current.liveFlushed = liveFirstDirtyAt < 0;
            stagedLive = current;
            RecordKnownLiveIdentity(current.serverId, current.snapshotId, current.snapshotRevision, current.synchronizedAt);
            string content = await SerializeOnWorkerAsync(current);
            await CommitLocalAsync(content);
            OnLiveContentChanged?.Invoke(content);
        }

        private void QueueListenerAdoption(LocalGameSave local, RemoteGameSave committed)
        {
            var acknowledged = NeoChangeListenerPatches.Copy(local.changeListeners);
            var received = NeoChangeListenerPatches.Copy(committed.changeListeners);
            bool changed = acknowledged.Count != received.Count;
            foreach (var root in acknowledged)
            {
                if (!received.TryGetValue(root.Key, out var other) || !NeoChangeListenerMap.Same(root.Value, other))
                {
                    changed = true;
                    break;
                }
            }
            if (changed)
                pendingListenerAdoption = (committed.snapshotId, received, acknowledged);
            liveListenerBaseline = changed ? acknowledged : received;
            local.changeListeners = received.Count == 0 ? null : received;
        }

        // ---------------------------------------------------------------------
        // Live save sessions (specs/live-save-sessions.md)
        // ---------------------------------------------------------------------

        /// <summary>
        /// True while this synchronizer runs its save as a live session:
        /// commits stage-and-stream into one live snapshot instead of
        /// appending classic cloud snapshots, and <see cref="NeoClient"/>
        /// auto-commits on every save-value write so the game never has to
        /// call save explicitly to be visualized live.
        /// </summary>
        public bool IsLiveSessionActive => LiveModeEnabled;

        /// <summary>Live sessions replace the classic cloud append whenever a
        /// realtime provider is registered (regardless of momentary connection
        /// state — offline flushes queue and compose) unless explicitly opted
        /// out via <see cref="NeoSaveOptions.LiveSessionsEnabled"/>.</summary>
        private bool LiveModeEnabled =>
            core.CloudEnabled
            && core.RealtimeProvider != null
            && core.Options.LiveSessionsEnabled;

        /// <summary>A fresh load is a fresh session basis: the fork is lazy
        /// (nothing staged, no live snapshot yet) and the loaded values become
        /// the diff baseline.</summary>
        private void ResetLiveSessionBasis(LocalGameSave loaded)
        {
            liveSnapshotId = null;
            stagedLive = null;
            pendingListenerAdoption = null;
            listenerAdoptionRetryGeneration++;
            listenerAdoptionRetryScheduled = false;
            listenerAdoptionRetrySeconds = 0;
            liveFirstDirtyAt = -1;
            liveBaseline = AsValuesObject(loaded.values) is JObject values
                ? (JObject)values.DeepClone()
                : null;
            liveStaticBindingBaseline =
                new Dictionary<string, string?>(loaded.staticBindings);
            liveStaticConstructionBaseline = CopyConstructions(loaded.staticConstructions);
            liveListenerBaseline = NeoChangeListenerPatches.Copy(loaded.changeListeners);
            RecordKnownLiveIdentity(
                loaded.serverId,
                loaded.snapshotId,
                loaded.snapshotRevision,
                loaded.synchronizedAt);
        }

        private void RecordKnownLiveIdentity(
            string? serverId,
            string? snapshotId,
            long snapshotRevision,
            double? synchronizedAt)
        {
            liveKnownServerId = serverId;
            liveKnownSnapshotId = snapshotId;
            liveKnownSnapshotRevision = snapshotRevision;
            liveKnownSynchronizedAt = synchronizedAt;
        }

        /// <summary>Fills server-identity fields the staged content does not
        /// carry from the synchronizer's authoritative record.</summary>
        private void MergeKnownLiveIdentityInto(LocalGameSave local)
        {
            if (string.IsNullOrEmpty(local.serverId))
                local.serverId = liveKnownServerId;
            if (string.IsNullOrEmpty(local.snapshotId))
                local.snapshotId = liveKnownSnapshotId;
            if (local.snapshotRevision < liveKnownSnapshotRevision)
                local.snapshotRevision = liveKnownSnapshotRevision;
            if (local.recordCache.descriptors.Count == 0
                && active?.recordCache is { } knownCache)
            {
                // Generated game save content intentionally omits the client-only
                // record cache. Preserve the synchronizer's OCC bases when that
                // content becomes the next staged local artifact.
                local.recordCache = knownCache;
            }
            local.synchronizedAt ??= liveKnownSynchronizedAt;
        }

        /// <summary>Persists a flushed local only while it is still the newest
        /// staged content: a stage that landed mid-flush already persisted
        /// newer content (and restamps identity with its own flush), so
        /// overwriting it would window data loss on a crash. The persisted
        /// copy is marked <see cref="LocalGameSave.liveFlushed"/> — it is
        /// exactly the server-acknowledged state.</summary>
        private async Awaitable PersistFlushedLocalAsync(LocalGameSave local)
        {
            if (!ReferenceEquals(stagedLive, local))
                return;
            local.liveFlushed = true;
            // Settle before the write: a stage landing across it marks itself
            // dirty again, and must not be cleared afterwards.
            SettleStagedDirty();
            fullDiffPending = false;
            liveFirstDirtyAt = -1;
            string content = await SerializeOnWorkerAsync(local);
            if (ReferenceEquals(stagedLive, local))
                await CommitLocalAsync(content);
        }

        /// <summary>
        /// Serializes a save on a worker: at 2,260 rows it costs ~6 ms, and
        /// flushes and commits run it while the game plays. The worker reads a
        /// detached copy, so the main thread can keep syncing meanwhile.
        /// </summary>
        private static async Awaitable<string> SerializeOnWorkerAsync(LocalGameSave save)
        {
            var copy = save.DetachedCopy();
            await Awaitable.BackgroundThreadAsync();
            try
            {
                return JsonConvert.SerializeObject(copy);
            }
            finally
            {
                await Awaitable.MainThreadAsync();
            }
        }

        /// <summary>
        /// Copies a whole values map on a worker (~15 ms at 2,260 rows). The
        /// caller must not edit <paramref name="values"/> until it completes.
        /// </summary>
        private static async Awaitable<JObject> CloneOnWorkerAsync(JObject values) =>
            await Task.Run(() => (JObject)values.DeepClone());

        /// <summary>
        /// Live-mode commit: write the local store immediately (durability never
        /// depends on the network) and mark the session dirty so the throttled
        /// flush pipeline picks the change up. An immediate flush runs
        /// alongside the local write, and success is raised once both settle.
        /// </summary>
        private async Awaitable StageLiveCommitAsync(
            string content,
            LocalGameSave local,
            bool flushImmediately,
            DirtyRecords? dirty)
        {
            State = NeoSaveSynchronizerState.Committing;
            try
            {
                // The game's serialized payload may not carry the server
                // identity — a save created from defaults has never seen it.
                // The synchronizer's own record is authoritative: without this
                // merge, every flush of a new save would look local-only and
                // re-enter the classic create/append path instead of patching
                // its live snapshot.
                MergeKnownLiveIdentityInto(local);

                // Stage before the local write settles: a flush finishing
                // across that wait must see this content as the newest, or
                // it would persist older content and clear this stage's dirt.
                if (dirty == null)
                    stagedDirty = null;
                else
                    stagedDirty?.MergeFrom(dirty);
                active = local;
                stagedLive = local;
                liveLastStagedAt = LiveClock();
                if (liveFirstDirtyAt < 0)
                    liveFirstDirtyAt = liveLastStagedAt;

                // The file store orders this write before the flush's own
                // persist, so the two can run together.
                var localWrite = CommitLocalAsync(content);
                if (flushImmediately)
                {
                    try
                    {
                        await FlushLiveNowAsync();
                    }
                    catch
                    {
                        await localWrite;
                        throw;
                    }
                }
                await localWrite;

                if (Kind == NeoSaveFileKind.Save)
                    core.RecordSavedFile(local, null);
                State = NeoSaveSynchronizerState.Ready;
                OnCommitSuccess?.Invoke(local);
                if (!flushImmediately)
                    KickLiveFlushLoop();
            }
            catch (Exception)
            {
                State = NeoSaveSynchronizerState.Error;
                throw;
            }
        }

        /// <summary>Starts the flush loop if it isn't already running.
        /// <c>async void</c> on purpose: the loop owns its lifetime, never
        /// throws past its own catch, and callers must not await it.</summary>
        private async void KickLiveFlushLoop()
        {
            if (liveFlushLoopRunning || liveTornDown)
                return;
            if (core.RealtimeProvider == null)
                return;
            liveFlushLoopRunning = true;
            try
            {
                await RunLiveFlushLoopAsync();
            }
            catch (Exception exception)
            {
                Debug.LogWarning(
                    $"[NeoCompose] Live flush loop for save \"{CustomId}\" stopped unexpectedly; " +
                    $"staged changes are retried on the next save or reconnect. " +
                    $"{exception.GetType().Name}: {exception.Message}");
            }
            finally
            {
                liveFlushLoopRunning = false;
            }
        }

        /// <summary>
        /// The throttle: waits out the trailing debounce window (restarted by
        /// each stage) bounded by the max-latency cap (anchored at the first
        /// unflushed stage), then flushes. Exits when nothing is dirty or the
        /// transport is down — the connection hook restarts it on reconnect.
        /// </summary>
        private async Awaitable RunLiveFlushLoopAsync()
        {
            while (!liveTornDown && liveFirstDirtyAt >= 0)
            {
                var now = LiveClock();
                var due = Math.Min(
                    liveLastStagedAt + LiveDebounceSeconds,
                    liveFirstDirtyAt + LiveMaxLatencySeconds);
                if (due > now)
                {
                    await LiveDelay(due - now);
                    continue;
                }

                var realtime = core.RealtimeProvider;
                if (realtime == null || !realtime.CanCommit)
                {
                    // Offline: staged deltas compose; resume on reconnect.
                    return;
                }

                await FlushLiveOnceSerializedAsync(realtime);
            }
        }

        private async Awaitable FlushLiveNowAsync()
        {
            if (liveTornDown || liveFirstDirtyAt < 0)
                return;

            var realtime = core.RealtimeProvider;
            if (realtime == null || !realtime.CanCommit)
            {
                KickLiveFlushLoop();
                return;
            }

            await FlushLiveOnceSerializedAsync(realtime);
        }

        /// <summary>True while a live flush runs, including its local persist
        /// on a worker.</summary>
        internal bool IsLiveFlushRunning => liveFlushOperationRunning;

        private async Awaitable FlushLiveOnceSerializedAsync(INeoRealtimeProvider realtime)
        {
            // Hydration and acknowledgement both advance the baseline. Hold one
            // while the other is running so an older capture cannot replace a
            // newer remote owner entry.
            while (liveFlushOperationRunning || realtimeRevisionApplyRunning)
            {
                if (realtimeRevisionApplyRunning)
                {
                    await WaitForRevisionApplyAsync();
                    continue;
                }
                var waiter = new AwaitableCompletionSource();
                liveFlushWaiters.Add(waiter);
                await waiter.Awaitable;
            }

            liveFlushOperationRunning = true;
            try
            {
                await FlushLiveOnceAsync(realtime);
            }
            finally
            {
                liveFlushOperationRunning = false;
                DrainRealtimeRevisions();
                var waiters = liveFlushWaiters.ToArray();
                liveFlushWaiters.Clear();
                foreach (var waiter in waiters)
                {
                    waiter.TrySetResult();
                }
            }
        }

        /// <summary>
        /// One flush: diff the staged values against the baseline, then fork
        /// (first flush of the session) or patch (every one after). All
        /// failures keep the dirty state staged — deltas compose — and re-arm
        /// the throttle so a failing transport is never hot-looped.
        /// </summary>
        private async Awaitable FlushLiveOnceAsync(INeoRealtimeProvider realtime)
        {
            var local = stagedLive;
            if (local == null)
            {
                liveFirstDirtyAt = -1;
                return;
            }

            // Re-merge at flush time: a stage that raced the create round-trip
            // copied identity before the create stamped it.
            MergeKnownLiveIdentityInto(local);

            // A save that has never synced has no head to fork from; create it
            // through the classic commit path and fork on a later flush.
            if (local.IsLocalOnly || string.IsNullOrEmpty(local.snapshotId))
            {
                await FlushLiveViaClassicCommitAsync(local);
                return;
            }

            var staged = AsValuesObject(local.values);
            if (staged == null)
            {
                Debug.LogWarning(
                    $"[NeoCompose] Save \"{CustomId}\" staged values are not a JSON object; " +
                    "live patching is impossible, falling back to a classic commit.");
                await FlushLiveViaClassicCommitAsync(local);
                return;
            }

            var baseline = liveBaseline ?? new JObject();
            var patch = BuildPendingPatch(
                baseline,
                staged,
                local.recordCache,
                liveStaticBindingBaseline,
                local.staticBindings,
                stagedDirty, liveListenerBaseline, local.changeListeners, local.listenerEndpoints,
                liveStaticConstructionBaseline, local.staticConstructions);
            if (patch.IsEmpty && (local.requiredSaveFormatRevision ?? NeoSaveFormat.LegacyRevision) <= (local.recordCache.requiredSaveFormatRevision ?? NeoSaveFormat.LegacyRevision))
            {
                if (ReferenceEquals(stagedLive, local))
                {
                    SettleStagedDirty();
                    liveFirstDirtyAt = -1;
                }
                return;
            }

            if (liveSnapshotId == null)
            {
                await ForkLiveSessionAsync(
                    realtime,
                    local,
                    staged,
                    patch,
                    local.snapshotId!,
                    local.snapshotRevision);
                return;
            }

            await PatchLiveBatchesAsync(realtime, local, staged, patch);
        }

        private async Awaitable<bool> PatchLiveBatchesAsync(
            INeoRealtimeProvider realtime,
            LocalGameSave local,
            JObject staged,
            NeoSavePatch patch)
        {
            // The next baseline is a whole-save copy (~15 ms at 2,260 rows).
            // Staged values are never edited in place, so a worker copies them
            // while the patch is on the network.
            var nextBaseline = Task.Run(() => (JObject)staged.DeepClone());
            foreach (var batch in SplitPatch(patch))
            {
                NeoLivePatchResult result;
                try
                {
                    result = await realtime.PatchLiveAsync(new NeoLivePatchRequest
                    {
                        requiredSaveFormatRevision = local.requiredSaveFormatRevision,
                        customId = CustomId,
                        snapshotId = liveSnapshotId!,
                        patch = batch,
                        updatedAt = local.updatedAt,
                    });
                }
                catch (Exception exception)
                {
                    HandleLiveFlushFailure(exception);
                    return false;
                }

                if (result.IsStaleTarget)
                {
                    // Preserve the already-acknowledged batch baselines, then
                    // re-fork only the remaining staged delta on the moved head.
                    liveSnapshotId = null;
                    var remaining = BuildPendingPatch(
                        liveBaseline ?? new JObject(),
                        staged,
                        local.recordCache,
                        liveStaticBindingBaseline,
                        local.staticBindings,
                        stagedDirty, liveListenerBaseline, local.changeListeners, local.listenerEndpoints,
                        liveStaticConstructionBaseline, local.staticConstructions);
                    await ForkLiveSessionAsync(
                        realtime,
                        local,
                        staged,
                        remaining,
                        result.ServerHead!.snapshotId,
                        result.ServerHead.snapshotRevision);
                    return false;
                }

                if (result.IsConflict)
                {
                    var conflictId = result.Conflict!.recordId;
                    if (result.Conflict.recordKind == NeoGameSaveRecordKinds.ChangeListeners
                        && batch.changes.Exists(change => change is GameSaveChangeListenersPatchChange listeners && listeners.rootId == conflictId))
                    {
                        var error = new NeoSaveConflictUnresolvedException(
                            $"Save '{CustomId}' record or listener baseline on '{conflictId}' changed remotely. " +
                            "Reload and reconcile the staged listeners before retrying.");
                        OnCommitError?.Invoke(error);
                        throw error;
                    }
                    // The next normalized patch uses this record's new OCC base.
                    var descriptor = result.Conflict!.currentDescriptor;
                    local.recordCache.descriptors[descriptor.LogicalKey] = descriptor;
                    liveFirstDirtyAt = LiveClock();
                    KickLiveFlushLoop();
                    return false;
                }

                foreach (var descriptor in result.ChangedDescriptors)
                {
                    local.recordCache.descriptors[descriptor.LogicalKey] = descriptor;
                }
                local.recordCache.requiredSaveFormatRevision = NeoSaveFormat.Combine(local.recordCache.requiredSaveFormatRevision, local.requiredSaveFormatRevision);
                local.recordCache.snapshotId = result.SnapshotId;
                // Acknowledgement descriptors omit untouched remote content.
                // Only record hydration advances recordCache.snapshotRevision.
                liveBaseline ??= new JObject();
                ApplyLocalChanges(liveBaseline, liveStaticBindingBaseline, batch, liveListenerBaseline, liveStaticConstructionBaseline);
                if (pendingListenerAdoption is { } adoption && adoption.snapshotId == result.SnapshotId)
                {
                    // A failed local adoption can outlive another successful flush.
                    // Its remote map and diff base must include that acknowledgement.
                    NeoChangeListenerPatches.Apply(adoption.received, batch);
                    NeoChangeListenerPatches.Apply(adoption.acknowledged, batch);
                }
                local.snapshotId = result.SnapshotId;
                local.snapshotRevision = result.SnapshotRevision;
                local.synchronizedAt = result.SynchronizedAt.EpochMilliseconds;
                RecordKnownLiveIdentity(
                    local.serverId,
                    result.SnapshotId,
                    result.SnapshotRevision,
                    local.synchronizedAt);
            }

            liveBaseline = await nextBaseline;
            liveStaticBindingBaseline =
                new Dictionary<string, string?>(local.staticBindings);
            liveStaticConstructionBaseline = CopyConstructions(local.staticConstructions);
            liveListenerBaseline = NeoChangeListenerPatches.Copy(local.changeListeners);
            await PersistFlushedLocalAsync(local);
            return true;
        }

        /// <summary>First flush of the session (or a re-fork after the live
        /// snapshot froze): fork the head, stamping this session's id.</summary>
        private async Awaitable ForkLiveSessionAsync(
            INeoRealtimeProvider realtime,
            LocalGameSave local,
            JObject staged,
            NeoSavePatch patch,
            string baseSnapshotId,
            long baseSnapshotRevision)
        {
            if (patch.changes.Count > 64)
            {
                NeoCommitResult stagedResult;
                try
                {
                    stagedResult = await core.StageSnapshotInChunksAsync(
                        CustomId,
                        BuildStagedSnapshotRequest(
                            local,
                            new SparseCommitBaseline
                            {
                                snapshotId = baseSnapshotId,
                                snapshotRevision = baseSnapshotRevision,
                            },
                            liveSessionId),
                        patch.changes);
                }
                catch (Exception exception)
                {
                    HandleLiveFlushFailure(exception);
                    return;
                }
                if (stagedResult.IsConflict)
                {
                    await ResolveLiveForkConflictAsync(
                        realtime,
                        local,
                        staged,
                        patch,
                        stagedResult.ServerHead!);
                    return;
                }
                await AdoptForkedHeadAsync(local, staged, stagedResult.CommittedSave!);
                await PersistFlushedLocalAsync(local);
                return;
            }

            var batches = SplitPatch(patch);
            if (batches.Count == 0)
                return;
            NeoCommitResult result;
            try
            {
                result = await realtime.ForkLiveAsync(
                    BuildLiveForkRequest(
                        local, batches[0], baseSnapshotId, baseSnapshotRevision));
            }
            catch (Exception exception)
            {
                HandleLiveFlushFailure(exception);
                return;
            }

            try
            {
                result = await HydrateRealtimeCommitResultAsync(
                    result, local.recordCache);
            }
            catch (Exception exception)
            {
                // The fork mutation may already have committed. Surface the read
                // failure and retain the staged local content; never repeat the
                // mutation merely because record materialization failed.
                HandleLiveFlushFailure(exception);
                return;
            }

            if (result.IsConflict)
            {
                await ResolveLiveForkConflictAsync(realtime, local, staged, patch, result.ServerHead!);
                return;
            }

            await AdoptForkedHeadAsync(local, staged, result.CommittedSave!);
            await PersistFlushedLocalAsync(local);
        }

        /// <summary>
        /// Fork-base conflict: the head moved between this session's load and
        /// its first flush. Resolved through the existing <see cref="OnConflict"/>
        /// contract — keep-remote adopts the server head (and tells the game via
        /// <see cref="OnLiveContentChanged"/>); keep-local re-forks on top of the
        /// moved head, so the per-key patch merges instead of overwriting.
        /// </summary>
        private async Awaitable ResolveLiveForkConflictAsync(
            INeoRealtimeProvider realtime,
            LocalGameSave local,
            JObject staged,
            NeoSavePatch patch,
            RemoteGameSave serverHead)
        {
            if (OnConflict == null)
            {
                throw new NeoSaveConflictUnresolvedException(
                    $"Save \"{CustomId}\" live session is based on a stale head and no OnConflict " +
                    "resolver is attached. Cloud sync requires a conflict resolver.");
            }

            State = NeoSaveSynchronizerState.Resolving;
            var continuation = new NeoSaveConflictContinuation();
            OnConflict.Invoke(new NeoSaveConflict(local, serverHead), continuation);
            var resolution = await continuation.Completion;
            State = NeoSaveSynchronizerState.Ready;

            if (resolution == NeoSaveConflictResolution.KeepRemote)
            {
                var adopted = LocalGameSave.FromRemote(serverHead);
                adopted.liveFlushed = true;
                RecordKnownLiveIdentity(
                    serverHead.serverId,
                    serverHead.snapshotId,
                    serverHead.snapshotRevision,
                    adopted.synchronizedAt);
                string adoptedContent = await SerializeOnWorkerAsync(adopted);
                await CommitLocalAsync(adoptedContent);
                var adoptedBaseline = AsValuesObject(serverHead.values) is JObject values
                    ? await CloneOnWorkerAsync(values)
                    : null;
                active = adopted;
                SettleStagedDirty();
                stagedLive = null;
                liveSnapshotId = null;
                liveBaseline = adoptedBaseline;
                liveStaticBindingBaseline =
                    new Dictionary<string, string?>(serverHead.staticBindings);
                liveStaticConstructionBaseline = CopyConstructions(serverHead.staticConstructions);
                liveListenerBaseline = NeoChangeListenerPatches.Copy(serverHead.changeListeners);
                liveFirstDirtyAt = -1;
                OnLiveContentChanged?.Invoke(adoptedContent);
                return;
            }

            var batches = SplitPatch(patch);
            if (batches.Count == 0)
                return;
            NeoCommitResult rebased;
            try
            {
                if (patch.changes.Count > 64)
                {
                    rebased = await core.StageSnapshotInChunksAsync(
                        CustomId,
                        BuildStagedSnapshotRequest(
                            local,
                            SparseCommitBaseline.FromRemote(serverHead),
                            liveSessionId),
                        patch.changes);
                }
                else
                {
                    rebased = await realtime.ForkLiveAsync(
                        BuildLiveForkRequest(
                            local,
                            batches[0],
                            serverHead.snapshotId,
                            serverHead.snapshotRevision));
                    rebased = await HydrateRealtimeCommitResultAsync(
                        rebased, serverHead.recordCache);
                }
            }
            catch (Exception exception)
            {
                HandleLiveFlushFailure(exception);
                return;
            }

            if (rebased.IsConflict)
            {
                throw new NeoSaveConflictUnresolvedException(
                    $"Save \"{CustomId}\" conflicted again while re-forking its live session; " +
                    "retry the commit.");
            }

            await AdoptForkedHeadAsync(local, staged, rebased.CommittedSave!);
            await PersistFlushedLocalAsync(local);
        }

        /// <summary>Local-only saves can't fork (no cloud head exists); the
        /// classic commit path creates the save with this session's id riding
        /// along, so the created head is a live snapshot from snapshot one and
        /// later flushes patch it directly. (If the save turned out to already
        /// exist server-side, the commit appends a classic snapshot — the id is
        /// ignored — and the next flush forks as usual.)</summary>
        private async Awaitable FlushLiveViaClassicCommitAsync(LocalGameSave local)
        {
            RemoteGameSave? committed;
            try
            {
                committed = await CommitToCloudAsync(
                    local,
                    replaceSnapshot: false,
                    createAsLiveSessionId: liveSessionId,
                    dirty: stagedDirty);
            }
            catch (Exception exception)
            {
                HandleLiveFlushFailure(exception);
                return;
            }

            if (committed == null)
            {
                // Best-effort cloud commit failed (already logged); stay dirty.
                ReArmLiveFlush();
                return;
            }

            var baseline = AsValuesObject(committed.values) is JObject values
                ? await CloneOnWorkerAsync(values)
                : null;
            if (!string.IsNullOrEmpty(committed.liveSessionId))
            {
                // The server stamped the created head live: it is this
                // session's live snapshot; subsequent flushes patch in place.
                liveSnapshotId = committed.snapshotId;
            }

            liveBaseline = baseline;
            liveStaticBindingBaseline =
                new Dictionary<string, string?>(committed.staticBindings);
            liveStaticConstructionBaseline = CopyConstructions(committed.staticConstructions);
            QueueListenerAdoption(local, committed);
            local.serverId = committed.serverId;
            local.snapshotId = committed.snapshotId;
            local.snapshotRevision = committed.snapshotRevision;
            local.requiredSaveFormatRevision = NeoSaveFormat.Combine(local.requiredSaveFormatRevision, committed.requiredSaveFormatRevision);
            local.recordCache = committed.recordCache;
            local.recordCache.requiredSaveFormatRevision = committed.requiredSaveFormatRevision;
            local.snapshotName = committed.snapshotName;
            local.synchronizedAt = committed.synchronizedAt.EpochMilliseconds;
            RecordKnownLiveIdentity(
                committed.serverId,
                committed.snapshotId,
                committed.snapshotRevision,
                local.synchronizedAt);
            await PersistFlushedLocalAsync(local);

            // A brand-new save never went through the load path (the new-draft
            // branch returns before AttachRealtimeHead), so the realtime head
            // subscription — the channel inbound co-editor patches arrive on —
            // does not exist yet. Now that the save has a cloud identity, the
            // subscription attaches cleanly; without it, web edits stream to
            // the server but never reach the running game.
            if (realtimeHeadSubscription == null)
            {
                AttachRealtimeHead();
            }
        }

        /// <summary>Adopts a successful fork: the committed snapshot becomes
        /// this session's live snapshot and the server's values the new diff
        /// baseline. The game-side values stay authoritative on the local copy;
        /// only identity/sync fields are restamped.</summary>
        private async Awaitable AdoptForkedHeadAsync(
            LocalGameSave local,
            JObject staged,
            RemoteGameSave committed)
        {
            var baselineSource = AsValuesObject(committed.values) ?? staged;
            var baseline = await CloneOnWorkerAsync(baselineSource);
            liveSnapshotId = committed.snapshotId;
            liveBaseline = baseline;
            liveStaticBindingBaseline =
                new Dictionary<string, string?>(committed.staticBindings);
            liveStaticConstructionBaseline = CopyConstructions(committed.staticConstructions);
            QueueListenerAdoption(local, committed);
            local.serverId = committed.serverId;
            local.snapshotId = committed.snapshotId;
            local.snapshotRevision = committed.snapshotRevision;
            local.requiredSaveFormatRevision = NeoSaveFormat.Combine(local.requiredSaveFormatRevision, committed.requiredSaveFormatRevision);
            local.recordCache = committed.recordCache;
            local.recordCache.requiredSaveFormatRevision = committed.requiredSaveFormatRevision;
            local.snapshotName = committed.snapshotName;
            local.synchronizedAt = committed.synchronizedAt.EpochMilliseconds;
            RecordKnownLiveIdentity(
                committed.serverId,
                committed.snapshotId,
                committed.snapshotRevision,
                local.synchronizedAt);
        }

        /// <summary>Transport-level flush failure: surface it, keep the dirty
        /// state staged (deltas compose into the next flush), and re-arm the
        /// throttle so a persistently failing transport backs off a full
        /// debounce window instead of hot-looping.</summary>
        private void HandleLiveFlushFailure(Exception exception)
        {
            OnCommitError?.Invoke(exception);
            if (IsTerminalLiveFlushFailure(exception))
            {
                StopLiveFlushRetries();
                if (exception is OperationCanceledException)
                    return;

                Debug.LogWarning(
                    $"[NeoCompose] Live flush for save \"{CustomId}\" stopped because the " +
                    $"realtime provider is no longer available. The staged change is in the " +
                    $"local store and reconciles on the next load. " +
                    $"{exception.GetType().Name}: {exception.Message}");
                return;
            }

            // A server-side rejection (the mutation round-tripped and the Convex
            // function returned an error) is permanent for the current payload,
            // not a transient transport hiccup: recomposing the same delta fails
            // again every flush. Surface it as an error so it is not lost in the
            // warning stream; the staged changes still compose forward and keep
            // retrying (a fix — new authored heads, a payload change — may make a
            // later flush succeed).
            if (IsServerRejection(exception))
            {
                Debug.LogError(
                    $"[NeoCompose] Live flush for save \"{CustomId}\" was rejected by the server; " +
                    $"the staged changes compose into the next flush and keep retrying, but this " +
                    $"payload will be rejected again until the underlying cause is resolved. " +
                    $"{exception.GetType().Name}: {exception.Message}");
                ReArmLiveFlush();
                return;
            }

            Debug.LogWarning(
                $"[NeoCompose] Live flush for save \"{CustomId}\" failed; the staged changes " +
                $"compose into the next flush. {exception.GetType().Name}: {exception.Message}");
            ReArmLiveFlush();
        }

        /// <summary>A live-flush failure is a server-side rejection — the mutation
        /// reached the server and its function returned an error — rather than a
        /// transient transport failure when it surfaces the Convex client's
        /// server-error envelope (<c>"&lt;Op&gt; '&lt;fn&gt;' failed: …"</c>,
        /// produced by the response parser for a <c>status:"error"</c> response).
        /// Client-side transport and not-connected guards throw other message
        /// shapes, so a non-match conservatively stays a warning.</summary>
        private static bool IsServerRejection(Exception exception)
        {
            if (exception is not InvalidOperationException)
                return false;
            return exception.Message.Contains("' failed:", StringComparison.Ordinal);
        }

        private bool IsTerminalLiveFlushFailure(Exception exception)
        {
            if (liveTornDown)
                return true;
            if (exception is ObjectDisposedException)
                return true;
            if (exception is OperationCanceledException)
                return true;
            return false;
        }

        private void StopLiveFlushRetries()
        {
            liveTornDown = true;
            liveFirstDirtyAt = -1;
            var realtime = core.RealtimeProvider;
            if (liveConnectionHook != null && realtime != null)
            {
                realtime.OnConnectionStateChanged -= liveConnectionHook;
                liveConnectionHook = null;
            }

            realtimeHeadSubscription?.Dispose();
            realtimeHeadSubscription = null;
        }

        private void ReArmLiveFlush()
        {
            var now = LiveClock();
            liveLastStagedAt = now;
            // Push the latency anchor forward too: it exists to cap stage
            // coalescing, not to force a hot loop against a failing transport.
            liveFirstDirtyAt = now;
        }

        private NeoLiveForkRequest BuildLiveForkRequest(
            LocalGameSave local,
            NeoSavePatch patch,
            string baseSnapshotId,
            long baseSnapshotRevision)
        {
            return new NeoLiveForkRequest
            {
                requiredSaveFormatRevision = local.requiredSaveFormatRevision,
                customId = string.IsNullOrEmpty(local.customId) ? CustomId : local.customId,
                liveSessionId = liveSessionId,
                baseSnapshotId = baseSnapshotId,
                baseSnapshotRevision = baseSnapshotRevision,
                version = local.version,
                patch = patch,
                platforms = local.platforms,
                systems = local.systems,
                inputDevices = local.inputDevices,
                updatedAt = local.updatedAt,
            };
        }

        private void OnLiveConnectionStateChanged(NeoRealtimeConnectionState state)
        {
            if (state != NeoRealtimeConnectionState.Connected)
                return;
            if (liveFirstDirtyAt < 0)
                return;
            KickLiveFlushLoop();
        }

        /// <summary>
        /// Builds one normalized change per dirty value record. Object rows
        /// become field operations; unknown/non-object shapes retain the
        /// record-level replace escape hatch.
        /// </summary>
        private NeoSavePatch BuildPendingPatch(
            JObject baseline,
            JObject staged,
            GameSaveRecordCache? cache,
            IReadOnlyDictionary<string, string?> baselineStaticBindings,
            IReadOnlyDictionary<string, string?> stagedStaticBindings,
            DirtyRecords? dirtyRecords,
            IReadOnlyDictionary<string, NeoChangeListenerMap>? baselineListeners = null,
            IReadOnlyDictionary<string, NeoChangeListenerMap>? stagedListeners = null,
            IReadOnlyDictionary<string, GameSaveListenerEndpointLocator>? listenerEndpoints = null,
            IReadOnlyList<NeoStaticConstruction>? baselineConstructions = null,
            IReadOnlyList<NeoStaticConstruction>? stagedConstructions = null)
        {
            if (dirtyRecords == null || dirtyRecords.IsEmpty)
            {
                // Opaque developer-authored local files and explicit imports do
                // not pass through generated setters. Diff them as a compatibility
                // escape hatch; generated runtime writes use the targeted path.
                return BuildLivePatch(
                    baseline,
                    staged,
                    cache,
                    baselineStaticBindings,
                    stagedStaticBindings, baselineListeners, stagedListeners, listenerEndpoints,
                    baselineConstructions, stagedConstructions);
            }

            var patch = new NeoSavePatch();
            foreach (var dirtyId in NeoCollections.SortedKeys(dirtyRecords.valueFields.Keys))
            {
                var descriptor = FindValueDescriptor(cache, dirtyId);
                var hasBaseline = baseline.TryGetValue(dirtyId, out var before);
                var hasStaged = staged.TryGetValue(dirtyId, out var after);
                if (!hasStaged)
                {
                    if (hasBaseline
                        && descriptor is
                        {
                            deleted: false, recordStateId: not null,
                            recordRevisionToken: not null
                        })
                    {
                        patch.changes.Add(new GameSaveValueRestoreToAuthoredChange
                        {
                            valueId = dirtyId,
                            baseRecordStateId = descriptor.recordStateId,
                            baseRecordRevisionToken = descriptor.recordRevisionToken,
                        });
                    }
                    continue;
                }
                if (hasBaseline && NeoSemanticJson.ProjectRecordsEqual(before, after))
                {
                    continue;
                }
                if (dirtyRecords.valueFields[dirtyId] != null
                    && before is JObject oldObject
                    && after is JObject newObject
                    && descriptor is
                    {
                        deleted: false, recordStateId: not null,
                        recordRevisionToken: not null
                    }
                    && OnlySafeRecordFieldsDiffer(oldObject, newObject))
                {
                    var fieldPatch = BuildValueFieldPatch(
                        dirtyId, oldObject, newObject, descriptor, dirtyRecords.valueFields[dirtyId]);
                    if (fieldPatch.set.Count != 0 || fieldPatch.unset.Count != 0)
                    {
                        patch.changes.Add(fieldPatch);
                    }
                    continue;
                }
                patch.changes.Add(new GameSaveValueReplaceChange
                {
                    valueId = dirtyId,
                    baseRecordStateId = descriptor is { deleted: false }
                        ? descriptor.recordStateId
                        : null,
                    baseRecordRevisionToken = descriptor is { deleted: false }
                        ? descriptor.recordRevisionToken
                        : null,
                    value = after!.DeepClone(),
                });
            }

            foreach (var memberId in NeoCollections.SortedKeys(dirtyRecords.staticBindings))
            {
                var descriptor = FindDescriptor(
                    cache, NeoGameSaveRecordKinds.StaticBinding, memberId);
                if (stagedStaticBindings.TryGetValue(memberId, out var valueId))
                {
                    if (baselineStaticBindings.TryGetValue(memberId, out var before)
                        && before == valueId)
                    {
                        continue;
                    }
                    patch.changes.Add(new GameSaveStaticBindingSetChange
                    {
                        memberId = memberId,
                        valueId = valueId,
                        baseRecordStateId = descriptor is { deleted: false }
                            ? descriptor.recordStateId
                            : null,
                        baseRecordRevisionToken = descriptor is { deleted: false }
                            ? descriptor.recordRevisionToken
                            : null,
                    });
                    continue;
                }
                if (baselineStaticBindings.ContainsKey(memberId)
                    && descriptor is
                    {
                        deleted: false, recordStateId: not null,
                        recordRevisionToken: not null
                    })
                {
                    patch.changes.Add(new GameSaveStaticBindingRestoreToAuthoredChange
                    {
                        memberId = memberId,
                        baseRecordStateId = descriptor.recordStateId,
                        baseRecordRevisionToken = descriptor.recordRevisionToken,
                    });
                }
            }
            AppendConstructionChanges(patch, baselineConstructions, stagedConstructions, cache);
            NeoChangeListenerPatches.AppendChanges(patch, baselineListeners, stagedListeners, cache, dirtyRecords.listenerOwners, listenerEndpoints);
            return patch;
        }

        internal static NeoSavePatch BuildLivePatch(
            JObject baseline,
            JObject staged,
            GameSaveRecordCache? cache = null,
            IReadOnlyDictionary<string, string?>? baselineStaticBindings = null,
            IReadOnlyDictionary<string, string?>? stagedStaticBindings = null,
            IReadOnlyDictionary<string, NeoChangeListenerMap>? baselineListeners = null,
            IReadOnlyDictionary<string, NeoChangeListenerMap>? stagedListeners = null,
            IReadOnlyDictionary<string, GameSaveListenerEndpointLocator>? listenerEndpoints = null,
            IReadOnlyList<NeoStaticConstruction>? baselineConstructions = null,
            IReadOnlyList<NeoStaticConstruction>? stagedConstructions = null)
        {
            var patch = new NeoSavePatch();
            foreach (var property in staged.Properties())
            {
                if (!baseline.TryGetValue(property.Name, out var existing)
                    || !NeoSemanticJson.ProjectRecordsEqual(existing, property.Value))
                {
                    var descriptor = FindValueDescriptor(cache, property.Name);
                    if (existing is JObject oldObject
                        && property.Value is JObject newObject
                        && descriptor is
                        {
                            deleted: false, recordStateId: not null,
                            recordRevisionToken: not null
                        }
                        && OnlySafeRecordFieldsDiffer(oldObject, newObject))
                    {
                        var fieldPatch = BuildValueFieldPatch(
                            property.Name, oldObject, newObject, descriptor);
                        if (fieldPatch.set.Count != 0 || fieldPatch.unset.Count != 0)
                        {
                            patch.changes.Add(fieldPatch);
                        }
                    }
                    else
                    {
                        patch.changes.Add(new GameSaveValueReplaceChange
                        {
                            valueId = property.Name,
                            baseRecordStateId = descriptor is { deleted: false }
                                ? descriptor.recordStateId
                                : null,
                            baseRecordRevisionToken = descriptor is { deleted: false }
                                ? descriptor.recordRevisionToken
                                : null,
                            value = property.Value.DeepClone(),
                        });
                    }
                }
            }

            foreach (var property in baseline.Properties())
            {
                if (!staged.ContainsKey(property.Name))
                {
                    var descriptor = FindValueDescriptor(cache, property.Name);
                    if (descriptor is
                        {
                            deleted: false, recordStateId: not null,
                            recordRevisionToken: not null
                        })
                    {
                        patch.changes.Add(new GameSaveValueRestoreToAuthoredChange
                        {
                            valueId = property.Name,
                            baseRecordStateId = descriptor.recordStateId,
                            baseRecordRevisionToken = descriptor.recordRevisionToken,
                        });
                    }
                }
            }

            if (baselineStaticBindings != null && stagedStaticBindings != null)
            {
                foreach (var binding in stagedStaticBindings)
                {
                    if (baselineStaticBindings.TryGetValue(binding.Key, out var existing)
                        && existing == binding.Value)
                    {
                        continue;
                    }
                    var descriptor = FindDescriptor(
                        cache, NeoGameSaveRecordKinds.StaticBinding, binding.Key);
                    patch.changes.Add(new GameSaveStaticBindingSetChange
                    {
                        memberId = binding.Key,
                        valueId = binding.Value,
                        baseRecordStateId = descriptor is { deleted: false }
                            ? descriptor.recordStateId
                            : null,
                        baseRecordRevisionToken = descriptor is { deleted: false }
                            ? descriptor.recordRevisionToken
                            : null,
                    });
                }
                foreach (var binding in baselineStaticBindings)
                {
                    if (stagedStaticBindings.ContainsKey(binding.Key))
                        continue;
                    var descriptor = FindDescriptor(
                        cache, NeoGameSaveRecordKinds.StaticBinding, binding.Key);
                    if (descriptor is not
                        {
                            deleted: false, recordStateId: not null,
                            recordRevisionToken: not null
                        })
                    {
                        continue;
                    }
                    patch.changes.Add(
                        new GameSaveStaticBindingRestoreToAuthoredChange
                        {
                            memberId = binding.Key,
                            baseRecordStateId = descriptor.recordStateId,
                            baseRecordRevisionToken = descriptor.recordRevisionToken,
                        });
                }
            }

            AppendConstructionChanges(patch, baselineConstructions, stagedConstructions, cache);
            NeoChangeListenerPatches.AppendChanges(patch, baselineListeners, stagedListeners, cache, endpoints: listenerEndpoints);
            return patch;
        }

        /// <summary>
        /// One change per construction whose value differs: a set for a new
        /// or changed construction, a restore for a dropped one with a live
        /// record. Constructions match structurally (P127 §5.3).
        /// </summary>
        private static void AppendConstructionChanges(
            NeoSavePatch patch,
            IReadOnlyList<NeoStaticConstruction>? baseline,
            IReadOnlyList<NeoStaticConstruction>? staged,
            GameSaveRecordCache? cache)
        {
            if ((baseline is null || baseline.Count == 0) && (staged is null || staged.Count == 0))
                return;
            var before = new Dictionary<(string, TypeBinding), string?>();
            if (baseline is not null)
            {
                foreach (NeoStaticConstruction entry in baseline)
                    before[(entry.memberId, entry.construction)] = entry.value;
            }
            var records = cache?.ConstructionDescriptors();
            var kept = new HashSet<(string, TypeBinding)>();
            if (staged is not null)
            {
                foreach (NeoStaticConstruction entry in staged)
                {
                    var key = (entry.memberId, entry.construction);
                    kept.Add(key);
                    if (before.TryGetValue(key, out string? prior) && prior == entry.value)
                        continue;
                    GameSaveRecordDescriptor? descriptor = null;
                    records?.TryGetValue(key, out descriptor);
                    patch.changes.Add(new GameSaveStaticBindingSetChange
                    {
                        memberId = entry.memberId,
                        construction = entry.construction,
                        valueId = entry.value,
                        baseRecordStateId = descriptor?.recordStateId,
                        baseRecordRevisionToken = descriptor?.recordRevisionToken,
                    });
                }
            }
            foreach (var key in before.Keys)
            {
                if (kept.Contains(key))
                    continue;
                GameSaveRecordDescriptor? descriptor = null;
                records?.TryGetValue(key, out descriptor);
                if (descriptor is not { recordStateId: not null, recordRevisionToken: not null })
                    continue;
                patch.changes.Add(new GameSaveStaticBindingRestoreToAuthoredChange
                {
                    memberId = key.Item1,
                    construction = key.Item2,
                    baseRecordStateId = descriptor.recordStateId,
                    baseRecordRevisionToken = descriptor.recordRevisionToken,
                });
            }
        }

        internal static List<NeoStaticConstruction> CopyConstructions(List<NeoStaticConstruction>? source) =>
            source is null ? new List<NeoStaticConstruction>() : source.ConvertAll(entry => new NeoStaticConstruction
            {
                memberId = entry.memberId,
                construction = entry.construction,
                value = entry.value,
            });

        private static GameSaveRecordDescriptor? FindValueDescriptor(
            GameSaveRecordCache? cache,
            string valueId) =>
            FindDescriptor(cache, NeoGameSaveRecordKinds.Value, valueId);

        private static GameSaveRecordDescriptor? FindDescriptor(
            GameSaveRecordCache? cache,
            string recordKind,
            string recordId)
        {
            if (cache == null)
                return null;
            cache.descriptors.TryGetValue(
                GameSaveRecordDescriptor.MakeLogicalKey(
                    recordKind, recordId),
                out var descriptor);
            return descriptor;
        }

        private static GameSaveValuePatchChange BuildValueFieldPatch(
            string valueId,
            JObject baseline,
            JObject staged,
            GameSaveRecordDescriptor descriptor,
            IReadOnlyCollection<string>? dirtyFields = null)
        {
            var change = new GameSaveValuePatchChange
            {
                valueId = valueId,
                baseRecordStateId = descriptor.recordStateId!,
                baseRecordRevisionToken = descriptor.recordRevisionToken!,
            };
            foreach (var field in staged.Properties())
            {
                if (!IsSafeRecordPatchField(field.Name))
                    continue;
                if (!baseline.TryGetValue(field.Name, out var before)
                    || !NeoSemanticJson.ValuesEqual(before, field.Value))
                {
                    change.set[field.Name] = field.Value.DeepClone();
                }
            }
            foreach (var field in baseline.Properties())
            {
                if (!IsSafeRecordPatchField(field.Name))
                    continue;
                if (!staged.ContainsKey(field.Name))
                    change.unset.Add(field.Name);
            }
            return change;
        }

        private static bool OnlySafeRecordFieldsDiffer(
            JObject baseline,
            JObject staged)
        {
            foreach (var field in baseline.Properties())
            {
                if (IsCanonicalOrTimestampField(field.Name))
                    continue;
                if (staged.TryGetValue(field.Name, out var after)
                    && NeoSemanticJson.ValuesEqual(field.Value, after))
                {
                    continue;
                }
                if (!IsSafeRecordPatchField(field.Name))
                    return false;
            }
            foreach (var field in staged.Properties())
            {
                if (IsCanonicalOrTimestampField(field.Name))
                    continue;
                if (baseline.TryGetValue(field.Name, out var before)
                    && NeoSemanticJson.ValuesEqual(before, field.Value))
                {
                    continue;
                }
                if (!IsSafeRecordPatchField(field.Name))
                    return false;
            }
            return true;
        }

        private static bool IsSafeRecordPatchField(string field) =>
            field == "value" || field == "mark";

        private static void ApplyLocalChanges(
            JObject values,
            IDictionary<string, string?> staticBindings,
            NeoSavePatch patch,
            IDictionary<string, NeoChangeListenerMap>? changeListeners = null,
            List<NeoStaticConstruction>? staticConstructions = null)
        {
            if (changeListeners is not null)
                NeoChangeListenerPatches.Apply(changeListeners, patch);
            foreach (var change in patch.changes)
            {
                switch (change)
                {
                    case GameSaveValueReplaceChange replace:
                        values[replace.valueId] = replace.value.DeepClone();
                        break;
                    case GameSaveValueRestoreToAuthoredChange restore:
                        values.Remove(restore.valueId);
                        break;
                    case GameSaveValuePatchChange fieldPatch:
                        {
                            if (values[fieldPatch.valueId] is not JObject row)
                                break;
                            foreach (var pair in fieldPatch.set)
                                row[pair.Key] = pair.Value.DeepClone();
                            foreach (var field in fieldPatch.unset)
                                row.Remove(field);
                            break;
                        }
                    case GameSaveStaticBindingSetChange { construction: null } binding:
                        staticBindings[binding.memberId] = binding.valueId;
                        break;
                    case GameSaveStaticBindingRestoreToAuthoredChange { construction: null } restoreBinding:
                        staticBindings.Remove(restoreBinding.memberId);
                        break;
                    case GameSaveStaticBindingSetChange binding:
                        SetConstruction(staticConstructions, binding.memberId, binding.construction!, binding.valueId);
                        break;
                    case GameSaveStaticBindingRestoreToAuthoredChange restoreBinding:
                        RemoveConstruction(staticConstructions, restoreBinding.memberId, restoreBinding.construction!);
                        break;
                }
            }
        }

        // Entries are replaced, never edited: baselines share them.
        private static void SetConstruction(List<NeoStaticConstruction>? constructions, string memberId, TypeBinding construction, string? valueId)
        {
            if (constructions is null)
                throw new InvalidOperationException($"A static construction change for member '{memberId}' has no construction list to apply to.");
            var entry = new NeoStaticConstruction { memberId = memberId, construction = construction, value = valueId };
            int index = constructions.FindIndex(existing => existing.memberId == memberId && existing.construction.Equals(construction));
            if (index < 0)
                constructions.Add(entry);
            else
                constructions[index] = entry;
        }

        private static void RemoveConstruction(List<NeoStaticConstruction>? constructions, string memberId, TypeBinding construction)
        {
            if (constructions is null)
                throw new InvalidOperationException($"A static construction restore for member '{memberId}' has no construction list to apply to.");
            constructions.RemoveAll(existing => existing.memberId == memberId && existing.construction.Equals(construction));
        }

        private static List<NeoSavePatch> SplitPatch(NeoSavePatch patch)
        {
            var batches = new List<NeoSavePatch>();
            for (var index = 0; index < patch.changes.Count; index += 64)
            {
                batches.Add(new NeoSavePatch
                {
                    changes = patch.changes.GetRange(index, Math.Min(64, patch.changes.Count - index)),
                });
            }
            if (batches.Count == 0)
                batches.Add(new NeoSavePatch());
            return batches;
        }

        private static bool IsCanonicalOrTimestampField(string field) =>
            field == "_id"
            || field == "projectId"
            || field == "id"
            || field == "mapKey"
            || field == "createdAt"
            || field == "updatedAt";

        /// <summary>The values map as a JSON object: a null token reads as an
        /// empty overlay; any other non-object shape is unpatchable (null).</summary>
        private static JObject? AsValuesObject(NeoSaveValues values)
        {
            if (values.Raw is JObject asObject)
                return asObject;
            if (values.IsNull)
                return new JObject();
            return null;
        }

        private static double DefaultLiveClock() =>
            System.Diagnostics.Stopwatch.GetTimestamp()
            / (double)System.Diagnostics.Stopwatch.Frequency;

        private static async Awaitable DefaultLiveDelay(double seconds)
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds));
        }

        /// <summary>Releases the realtime subscriptions and hooks, kicking one
        /// best-effort teardown flush first so a session's last edits go out
        /// when the transport is still up.</summary>
        public void Dispose()
        {
            if (liveTornDown)
                return;

            var realtime = core.RealtimeProvider;
            bool shouldFlush =
                liveFirstDirtyAt >= 0
                && LiveModeEnabled
                && realtime != null
                && realtime.CanCommit;

            liveTornDown = true;
            if (liveConnectionHook != null && realtime != null)
            {
                realtime.OnConnectionStateChanged -= liveConnectionHook;
                liveConnectionHook = null;
            }

            realtimeHeadSubscription?.Dispose();
            realtimeHeadSubscription = null;

            if (shouldFlush)
            {
                KickTeardownFlush(realtime!);
            }
        }

        /// <summary><c>async void</c> on purpose: Dispose cannot await, and the
        /// teardown flush is strictly best-effort.</summary>
        private async void KickTeardownFlush(INeoRealtimeProvider realtime)
        {
            try
            {
                await FlushLiveOnceSerializedAsync(realtime);
            }
            catch (Exception exception)
            {
                Debug.LogWarning(
                    $"[NeoCompose] Teardown flush for save \"{CustomId}\" failed; the change " +
                    $"is in the local store and reconciles on the next load. " +
                    $"{exception.GetType().Name}: {exception.Message}");
            }
        }

        /// <summary>Archives the active save (cloud + list); raises <see cref="OnSaveArchived"/>.</summary>
        public async Awaitable ArchiveAsync()
        {
            ThrowIfUserFile("archived");
            if (core.ApiClient != null)
            {
                await core.ApiClient.ArchiveSaveAsync(CustomId);
            }

            await core.LocalStore.DeleteSaveAsync(CustomId);
            core.RecordArchivedSave(CustomId);
            realtimeHeadSubscription?.Dispose();
            realtimeHeadSubscription = null;
            OnSaveArchived?.Invoke(CustomId);
        }

        /// <summary>Archives a single snapshot (cloud only); raises <see cref="OnSnapshotArchived"/>.</summary>
        public async Awaitable ArchiveSnapshotAsync(string snapshotId)
        {
            if (core.ApiClient == null)
            {
                throw new InvalidOperationException(
                    "Snapshot archival requires cloud sync (no API client is configured).");
            }

            var updated = await core.ApiClient.ArchiveSnapshotAsync(CustomId, snapshotId);
            active = LocalGameSave.FromRemote(updated);
            OnSnapshotArchived?.Invoke(snapshotId);
        }

        /// <summary>
        /// Resolves the full cloud head for a load: none when cloud sync is off;
        /// a recent full detail/realtime head when available; otherwise a fresh,
        /// failure-tolerant detail fetch. Payload-light list rows never satisfy it.
        /// </summary>
        private async Awaitable<RemoteGameSave?> ResolveRemoteForLoadAsync()
        {
            if (core.ApiClient == null)
                return null;
            if (core.TryGetFreshRemote(CustomId, out var cached))
                return cached;
            return await SafeGetRemoteAsync(CustomId);
        }

        private async Awaitable<RemoteGameSave?> SafeGetRemoteAsync(string customId)
        {
            try
            {
                return await core.ApiClient!.GetSaveAsync(customId);
            }
            catch (Exception)
            {
                // Cloud unavailable — not signed in, missing, forbidden, or offline — is
                // not fatal to a local load: playing a local save never requires sign-in.
                // The cloud copy layers back in once the player signs in and reloads.
                return null;
            }
        }

        private string ResolveSaveName(string? existing)
        {
            if (Kind == NeoSaveFileKind.User)
                return UserFileName;
            if (!string.IsNullOrWhiteSpace(existing))
                return existing!;
            if (!string.IsNullOrWhiteSpace(draftName))
                return draftName!;
            var configuredName = core.Options.BuildSaveName?.Invoke();
            return string.IsNullOrWhiteSpace(configuredName)
                ? $"Save {DateTime.UtcNow:yyyy-MM-dd HH:mm}"
                : configuredName!;
        }

        private NeoSaveCommitRequest BuildCommitRequest(
            LocalGameSave local, string? baseSnapshotId, string? createAsLiveSessionId = null)
        {
            // Storage partitions (§6): the locally-staged overlay is merged
            // (all partitions in one map — the durable local shape); the
            // commit wire splits by each row's mapKey stamp so the server
            // stores one snapshot doc per dirty partition. Overlays with no
            // stamped rows pass through untouched (partitions == null keeps
            // the pre-partition commit shape).
            var (mainValues, partitions) = NeoSaveValuePartitions.Split(local.values);
            return new NeoSaveCommitRequest
            {
                customId = string.IsNullOrEmpty(local.customId) ? CustomId : local.customId,
                name = local.name,
                version = local.version,
                targetReleaseChannelId = core.TargetReleaseChannelId,
                values = mainValues,
                staticBindings = local.staticBindings,
                staticConstructions = local.staticConstructions,
                changeListeners = local.changeListeners,
                listenerEndpoints = local.listenerEndpoints is null ? null : new List<GameSaveListenerEndpointLocator>(local.listenerEndpoints.Values),
                requiredSaveFormatRevision = local.requiredSaveFormatRevision,
                valuePartitions = partitions,
                platforms = local.platforms,
                systems = local.systems,
                inputDevices = local.inputDevices,
                createdAt = local.createdAt,
                updatedAt = local.updatedAt,
                baseSnapshotId = baseSnapshotId,
                snapshotName = local.snapshotName,
                liveSessionId = createAsLiveSessionId,
                kind = Kind == NeoSaveFileKind.User ? UserFileKind : null,
            };
        }

        private static List<GameSaveRecordChange>? BuildInitialRecordChanges(
            LocalGameSave local)
        {
            var values = AsValuesObject(local.values);
            if (values == null)
                return null;
            return BuildLivePatch(
                    new JObject(),
                    values,
                    cache: null,
                    baselineStaticBindings:
                        new Dictionary<string, string?>(),
                    stagedStaticBindings: local.staticBindings,
                    stagedListeners: local.changeListeners, listenerEndpoints: local.listenerEndpoints,
                    stagedConstructions: local.staticConstructions)
                .changes;
        }

        private static NeoChunkedCreateRequest BuildChunkedCreateRequest(
            NeoSaveCommitRequest request) =>
            new NeoChunkedCreateRequest
            {
                requiredSaveFormatRevision = request.requiredSaveFormatRevision,
                customId = request.customId,
                name = request.name,
                version = request.version,
                targetReleaseChannelId = request.targetReleaseChannelId,
                snapshotName = request.snapshotName,
                liveSessionId = request.liveSessionId,
                platforms = request.platforms,
                systems = request.systems,
                inputDevices = request.inputDevices,
                createdAt = request.createdAt,
                updatedAt = request.updatedAt,
                kind = request.kind,
            };
    }
}
