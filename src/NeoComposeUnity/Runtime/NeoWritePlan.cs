// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    internal sealed class NeoPreparedLayerRecords<T>
    {
        internal readonly List<T> Records;
        internal readonly HashSet<string> DependencyIds;
        internal NeoPreparedLayerRecords(List<T> records, HashSet<string> dependencyIds)
        {
            Records = records;
            DependencyIds = dependencyIds;
        }
    }

    /// <summary>One tile layer's flattened records and what flattening them read.</summary>
    internal sealed class NeoTileLayerBuild
    {
        internal readonly List<NeoTilePlacementRecord> Records = new();
        internal NeoTileGridLookupCache.RangeIndex? Ranges;
        internal bool SkippedEntries;
        /// <summary>Every row read; a committed write to any re-flattens the layer.</summary>
        internal readonly HashSet<string> DependencyIds = new();
        /// <summary>
        /// The Enabled and nested Position rows carried links read. A runtime
        /// leaf write skips the plan, so these re-flatten the layer from the
        /// leaf path instead (<see cref="NeoTileGridLookupCache.InvalidateLeaf"/>).
        /// </summary>
        /// <summary>The object-carried links that flatten into this layer, enabled or not.</summary>
        internal readonly HashSet<string> CarriedLinkIds = new();
    }

    /// <summary>A prepared data edit. Building it never changes the live graph.</summary>
    internal sealed class NeoWritePlan
    {
        internal readonly NeoClient Client;
        internal readonly int? RequiredSaveFormatRevision;
        internal long BaseRevision
        {
            get; private set;
        }
        internal (string gridId, string layerId, string listId, string instanceId)? ObjectInsertion;
        // The validated link order is the order published by this same plan.
        internal int? ValidatedObjectSlot;
        internal NeoMemberList? RefreshedInsertionList;
        internal string? PlacementGridId;
        internal (string id, long revision)? CheckedSessionMove;
        // The promotion walk already collected the graph that moved.
        internal HashSet<string>? PromotedRows;
        internal int DetachedMoveVersion = -1;
        internal int FreshPlacementVersion = -1;
        internal ObjectMemberValue? NewVariant;
        internal NeoClient.ConstructionSnapshot? VariantRecipe;

        internal bool RetiredOutsideGrid;
        internal bool ReclaimingEntries;
        // Only immediate removals have no intervening reads between the
        // ownership walk and commit. Other plans may open more fields.
        internal bool RemovingLayerEntries;
        // Collections most writes never fill are allocated on first use.
        internal HashSet<string>? UnchangedValueIds;
        internal NeoTileRecolor? Recolor;
        internal List<NeoValidatedTileConversion>? ValidatedTileConversions;
        internal List<NeoValidatedObjectRefresh>? ValidatedObjectRefreshes;
        internal Dictionary<(string gridId, string layerId), NeoTileLayerBuild>? PreparedTileLayers;
        internal Dictionary<(string gridId, string layerId), NeoPreparedLayerRecords<NeoObjectPlacementRecord>>? PreparedObjectLayers;
        // Sized for a collection write: its row, and an entry with a few fields.
        internal readonly Dictionary<(NeoValueOwnership ownership, string id), MemberValue?> Rows;

        // Each moved value has one write in the destination and one removal
        // at its source. Reserve both together before descending into fields.
        internal void ReserveTransfer(int count)
        {
            Rows.EnsureCapacity(2 * count);
            (rowOptions ??= new()).EnsureCapacity(count);
        }

        // Counts staged row and binding changes, so a replay prepared against
        // this plan can tell the plan still matches it.
        internal int Version;
        // How many of those stagings were plain leaf replacements.
        private int leafStages;
        internal List<NeoClient.ClonedGraph>? ClonedGraphs;
        // An imported row often carries both flags. Keep one entry for its
        // publication and partition metadata, including across rollback.
        private Dictionary<(NeoValueOwnership ownership, string id), RowOptions>? rowOptions;
        internal readonly struct RowOptions
        {
            internal readonly string? ChangedField;
            internal readonly bool Silent;
            internal readonly bool ExplicitPartition;
            internal readonly bool VisibleLeaf;
            /// <summary>The slot a saved object moves to, when the rows it owns still need that slot's partition.</summary>
            internal readonly Member? MovedAs;

            internal RowOptions(string? field, bool silent, bool explicitPartition, bool visibleLeaf = false, Member? movedAs = null)
            {
                MovedAs = movedAs;
                VisibleLeaf = visibleLeaf;
                ChangedField = field;
                Silent = silent;
                ExplicitPartition = explicitPartition;
            }
        }

        internal Dictionary<string, MemberValue>? DetachedObjects;
        internal MemberValue? DetachedRow;
        internal NeoMemberList? DetachedList;
        internal ObjectMemberValue? DetachedSource;
        internal string? ValidatedObjectRemovalGrid;
        internal Dictionary<string, List<string>>? RemovedObjectEntries;
        // Most plans bind no static; they share one empty map until the first Bind.
        private static readonly Dictionary<(NeoValueOwnership ownership, string memberId), (bool present, string? valueId)> NoBindings = new();
        private Dictionary<(NeoValueOwnership ownership, string memberId), (bool present, string? valueId)>? bindings;
        /// <summary>The staged static bindings. Read-only: <see cref="Bind"/> writes them.</summary>
        internal Dictionary<(NeoValueOwnership ownership, string memberId), (bool present, string? valueId)> Bindings => bindings ?? NoBindings;
        private Dictionary<NeoMember, string>? nodeBindings;
        private Callbacks afterCommit;
        private Callbacks afterNotifications;
        // The collection mutators behind this plan: almost always one.
        private NeoMember? reportingNode;
        private List<NeoMember>? moreReportingNodes;
        private sealed class MembershipChanges
        {
            internal readonly HashSet<string> Ids = new(StringComparer.Ordinal);
            internal HashSet<string>? Pending;
            internal NeoClient.Membership? Source;
            internal NeoClient.Membership? View;
        }

        private Dictionary<string, MembershipChanges>? changedMembers;

        private void IndexMembership(string id, string? proposed) =>
            Client.IndexChangedMember(this, id, proposed);

        internal void IndexMember(string container, string id)
        {
            if (!changedMembers!.TryGetValue(container, out var changes))
                changedMembers[container] = changes = new();
            changes.Ids.Add(id);
            if (changes.View != null)
                (changes.Pending ??= new(StringComparer.Ordinal)).Add(id);
        }

        private MembershipChanges? ChangesFor(string container)
        {
            if (changedMembers == null)
            {
                changedMembers = new(StringComparer.Ordinal);
                foreach (var pair in Rows)
                    IndexMembership(pair.Key.id, pair.Value?.containerId);
            }
            return changedMembers.GetValueOrDefault(container);
        }

        internal bool StagesMembersOf(string containerId) => ChangesFor(containerId) is not null;

        internal NeoClient.Membership MembershipFor(string container, NeoClient.Membership source)
        {
            var changes = ChangesFor(container);
            if (changes == null)
                return source;
            var view = changes.View;
            HashSet<string>? pending = changes.Pending;
            if (!ReferenceEquals(changes.Source, source) || view == null)
            {
                view = source;
                pending = changes.Ids;
            }
            if (pending is { Count: > 0 })
                view = view.Apply(Client, container, pending, this);
            changes.Pending?.Clear();
            changes.Source = source;
            changes.View = view;
            return view;
        }

        // A child's staged parent, or a set when more than one row links it,
        // rented from the client until the commit ends.
        private Dictionary<string, object>? parentCandidates;
        private Dictionary<string, HashSet<(NeoValueOwnership scope, string id)>>? copiedListenerCarriers;
        // Each staged row's prior state while a checkpoint is open.
        private List<RowEntry>? journal;
        private List<((NeoValueOwnership ownership, string memberId, TypeBinding construction) key, bool present, string? previous)>? constructionJournal;
        private int openCheckpoints;
        internal Dictionary<(NeoValueOwnership ownership, NeoValueOwnership scope, string rootId, string ownerId), Dictionary<string, NeoDelegateValue[]>?>? ListenerEntries;
        private List<((NeoValueOwnership ownership, NeoValueOwnership scope, string rootId, string ownerId) key, bool present, Dictionary<string, NeoDelegateValue[]>? entry)>? listenerJournal;
        internal readonly struct ListenerMove
        {
            internal readonly NeoValueOwnership Scope;
            internal readonly string Root;
            internal readonly NeoValueOwnership Target;
            internal readonly string OwnerId;
            internal readonly string TargetOwnerId;
            internal ListenerMove(NeoValueOwnership scope, string root, NeoValueOwnership target,
                string ownerId, string? targetOwnerId = null)
            {
                Scope = scope;
                Root = root;
                Target = target;
                OwnerId = ownerId;
                TargetOwnerId = targetOwnerId ?? ownerId;
            }
        }
        internal Dictionary<(NeoValueOwnership scope, string id), ListenerMove>? ListenerMoves;
        // Null scope follows pre-commit global receiver resolution. An explicit
        // scope identifies an owner, or a durable receiver in the Save store.
        private Dictionary<(NeoValueOwnership? scope, string id), string>? listenerRenames;
        private List<((NeoValueOwnership scope, string id) key, bool present, ListenerMove previous)>? listenerMoveJournal;

        internal void SetListenerMove((NeoValueOwnership scope, string id) key, ListenerMove move)
        {
            ListenerMoves ??= new();
            bool present = ListenerMoves.TryGetValue(key, out var previous);
            if (!present || previous.TargetOwnerId != move.TargetOwnerId)
                listenerRenames = null;
            if (openCheckpoints != 0)
                (listenerMoveJournal ??= new()).Add((key, present, previous));
            ListenerMoves[key] = move;
        }

        internal Dictionary<(NeoValueOwnership? scope, string id), string> ListenerRenames()
        {
            if (listenerRenames is not null)
                return listenerRenames;
            listenerRenames = new();
            if (ListenerMoves is not null)
                foreach (var pair in ListenerMoves)
                    if (pair.Key.id != pair.Value.TargetOwnerId)
                    {
                        listenerRenames[pair.Key] = pair.Value.TargetOwnerId;
                        if (!Client.TryGetCommittedOwnership(pair.Key.id, out var scope) || scope == pair.Key.scope)
                            listenerRenames[(null, pair.Key.id)] = pair.Value.TargetOwnerId;
                    }
            return listenerRenames;
        }
        internal bool FindListenerMove(NeoValueOwnership scope, string id,
            out (NeoValueOwnership scope, string id) key, out ListenerMove move)
        {
            key = (scope, id);
            move = default;
            if (ListenerMoves is null)
                return false;
            if (ListenerMoves.TryGetValue(key, out move))
                return true;
            key = (NeoValueOwnership.Session, id);
            return scope == Client.PersistedOwnership && ListenerMoves.TryGetValue(key, out move) && move.Target == scope;
        }

        /// <summary>The held script batch this plan stages for, which every row it stages touches.</summary>
        internal NeoWriteBatch? HeldBy;
        internal NeoScript.LocalCollectionSelections.Publication? LocalSelections;

        internal NeoWritePlan(NeoClient client, int? requiredSaveFormatRevision = null)
        {
            Client = client;
            RequiredSaveFormatRevision = requiredSaveFormatRevision;
            BaseRevision = client.WriteRevision;
            Rows = new(8);
        }

        // Only synchronous writers borrow a plan. Nested writes get their
        // own, and a suspended container notification can keep its plan.
        internal readonly struct Immediate : IDisposable
        {
            internal readonly NeoWritePlan Plan;

            private readonly bool retiring;

            internal Immediate(NeoClient client, bool retiring = false)
            {
                this.retiring = retiring;
                ref var spare = ref (retiring ? ref client.SpareRemovalPlan : ref client.SpareImmediatePlan);
                Plan = spare ?? new NeoWritePlan(client);
                spare = null;
                Plan.Rebase();
            }

            public void Dispose()
            {
                if (Plan is null || !Plan.Client.CanReturnImmediatePlan || !Plan.ResetImmediate())
                    return;
                if (retiring)
                    Plan.Client.SpareRemovalPlan = Plan;
                else
                    Plan.Client.SpareImmediatePlan = Plan;
            }
        }

        // Reuse only the small, flat plans. A graph, checkpoint, listener or
        // binding can retain state outside this write's lifetime.
        private bool ResetImmediate()
        {
            if (Rows.EnsureCapacity(0) > 512 || rowOptions?.EnsureCapacity(0) > 512
                || HeldBy != null || LocalSelections != null || openCheckpoints != 0 || journal != null
                || constructionJournal != null || listenerJournal != null || listenerMoveJournal != null
                || bindings != null || nodeBindings != null || copiedListenerCarriers != null
                || ListenerEntries != null || ListenerMoves != null || listenerRenames != null
                || ConstructionBindings != null || constructionsByValue != null
                || ReplacesStaticConstructions || StaticConstructionSnapshot != null
                || ClonedGraphs != null || ObjectInsertion != null || CheckedSessionMove != null
                || PromotedRows != null || ValidatedObjectSlot != null || RefreshedInsertionList != null
                || Recolor != null || UnchangedValueIds != null || ValidatedTileConversions != null || ValidatedObjectRefreshes != null
                || PreparedTileLayers != null || PreparedObjectLayers != null
                || DetachedMoveVersion != -1 || FreshPlacementVersion != -1)
                return false;
            Rows.Clear();
            rowOptions?.Clear();
            DetachedObjects?.Clear();
            RemovedObjectEntries?.Clear();
            singleRemoval?.Clear();
            NewVariant = null;
            VariantRecipe = null;
            DetachedRow = null;
            DetachedList = null;
            DetachedSource = null;
            ValidatedObjectRemovalGrid = null;
            PlacementGridId = null;
            RetiredOutsideGrid = false;
            ReclaimingEntries = false;
            RemovingLayerEntries = false;
            reportingNode = null;
            moreReportingNodes = null;
            parentCandidates = null;
            afterCommit.Clear();
            afterNotifications.Clear();
            changedMembers = null;
            HasSavedMoves = StagedMoveStamps = false;
            AdoptedPartitions = null;
            Version = leafStages = 0;
            Installed = false;
            return true;
        }

        private List<string>? singleRemoval;

        internal void RecordSingleRemoval(string list, string id)
        {
            (singleRemoval ??= new(1)).Add(id);
            (RemovedObjectEntries ??= new())[list] = singleRemoval;
        }

        /// <summary>
        /// Takes the current revision as this plan's base. A held script batch
        /// commits before anything else reads or writes a row it stages. Static
        /// initialization also rebases after its initializer side effects run.
        /// </summary>
        internal void Rebase() => BaseRevision = Client.WriteRevision;

        /// <summary>A static initializer's committed side effects supersede its pending copies.</summary>
        internal void RefreshCommittedOverlaps(NeoWritePlan committed)
        {
            foreach (var pair in committed.Rows)
                if (Rows.ContainsKey(pair.Key))
                {
                    Record(pair.Key);
                    Restage(pair.Key, pair.Value);
                    var options = Options(pair.Key);
                    if (options.VisibleLeaf)
                        SetOptions(pair.Key, new RowOptions(options.ChangedField, options.Silent, options.ExplicitPartition, movedAs: options.MovedAs));
                }
            if (ConstructionBindings is not null && committed.ConstructionBindings is not null)
                foreach (var pair in committed.ConstructionBindings)
                    if (ConstructionBindings.ContainsKey(pair.Key))
                        BindConstruction(pair.Key.ownership, pair.Key.memberId, pair.Key.construction, pair.Value);
        }

        /// <summary>Opens a checkpoint <see cref="Rollback"/> returns the plan to.</summary>
        internal Checkpoint Open()
        {
            openCheckpoints++;
            return new Checkpoint((journal ??= new List<RowEntry>()).Count, afterCommit.Count, listenerJournal?.Count ?? 0, listenerMoveJournal?.Count ?? 0, LocalSelections?.JournalCount ?? 0, constructionJournal?.Count ?? 0);
        }

        /// <summary>Keeps what was staged since the last open checkpoint.</summary>
        internal void Close()
        {
            if (--openCheckpoints == 0)
            {
                journal!.Clear();
                constructionJournal?.Clear();
                listenerJournal?.Clear();
                listenerMoveJournal?.Clear();
            }
        }

        /// <summary>Drops what was staged since <paramref name="checkpoint"/>.</summary>
        internal void Rollback(Checkpoint checkpoint)
        {
            NeoScript.NSGetterEvaluator.DiscardStoredEquality(Client);
            listenerRenames = null;
            LocalSelections?.Rollback(checkpoint.LocalSelections);
            if (listenerMoveJournal is not null)
            {
                for (int index = listenerMoveJournal.Count - 1; index >= checkpoint.ListenerMoveJournal; index--)
                {
                    var entry = listenerMoveJournal[index];
                    if (entry.present)
                        ListenerMoves![entry.key] = entry.previous;
                    else
                        ListenerMoves!.Remove(entry.key);
                }
                listenerMoveJournal.RemoveRange(checkpoint.ListenerMoveJournal, listenerMoveJournal.Count - checkpoint.ListenerMoveJournal);
            }
            if (listenerJournal is not null)
            {
                for (int index = listenerJournal.Count - 1; index >= checkpoint.ListenerJournal; index--)
                {
                    var entry = listenerJournal[index];
                    if (entry.present)
                        ListenerEntries![entry.key] = entry.entry;
                    else
                        ListenerEntries!.Remove(entry.key);
                    Version++;
                }
                listenerJournal.RemoveRange(checkpoint.ListenerJournal, listenerJournal.Count - checkpoint.ListenerJournal);
            }
            if (constructionJournal is not null)
            {
                for (int index = constructionJournal.Count - 1; index >= checkpoint.Constructions; index--)
                {
                    var entry = constructionJournal[index];
                    RemoveConstructionValue(entry.key);
                    if (entry.present)
                    {
                        ConstructionBindings![entry.key] = entry.previous;
                        AddConstructionValue(entry.key, entry.previous);
                    }
                    else
                        ConstructionBindings!.Remove(entry.key);
                    Version++;
                }
                constructionJournal.RemoveRange(checkpoint.Constructions, constructionJournal.Count - checkpoint.Constructions);
            }
            for (int index = journal!.Count - 1; index >= checkpoint.Journal; index--)
            {
                RowEntry entry = journal[index];
                Version++;
                if (entry.Staged)
                    Rows[entry.Key] = entry.Row;
                else
                    Rows.Remove(entry.Key);
                SetOptions(entry.Key, entry.Options);
            }
            journal.RemoveRange(checkpoint.Journal, journal.Count - checkpoint.Journal);
            afterCommit.Truncate(checkpoint.AfterCommit);
            changedMembers = null;
            copiedListenerCarriers = null;
            ReleaseParentCandidates();
            Close();
        }

        private void Record((NeoValueOwnership ownership, string id) key)
        {
            if (openCheckpoints == 0)
                return;
            bool staged = Rows.TryGetValue(key, out MemberValue? row);
            journal!.Add(new RowEntry(key, staged, row, Options(key)));
        }

        internal readonly struct Checkpoint
        {
            internal readonly int Journal;
            internal readonly int AfterCommit;
            internal readonly int ListenerJournal;
            internal readonly int ListenerMoveJournal;
            internal readonly int LocalSelections;
            internal readonly int Constructions;

            internal Checkpoint(int journal, int afterCommit, int listenerJournal, int listenerMoveJournal, int localSelections, int constructions)
            {
                Journal = journal;
                AfterCommit = afterCommit;
                ListenerJournal = listenerJournal;
                ListenerMoveJournal = listenerMoveJournal;
                LocalSelections = localSelections;
                Constructions = constructions;
            }
        }

        private readonly struct RowEntry
        {
            internal readonly (NeoValueOwnership ownership, string id) Key;
            internal readonly bool Staged;
            internal readonly MemberValue? Row;
            internal readonly RowOptions Options;

            internal RowEntry((NeoValueOwnership ownership, string id) key, bool staged, MemberValue? row, RowOptions options)
            {
                Key = key;
                Staged = staged;
                Row = row;
                Options = options;
            }
        }

        // A predicate can replace the filtered set without reading it.
        // Flush only overlapping writes, and never revive a stale plan.
        private void ObserveSetRemoval(string id)
        {
            if (Client.SetRemovals is not { } pending || !pending.AffectedByWrite(id))
                return;
            bool current = BaseRevision == Client.WriteRevision;
            pending.Flush();
            if (current && Client.WriteRevision == BaseRevision + 1)
                Rebase();
        }

        internal void Set(NeoValueOwnership ownership, MemberValue row, string? changedField = null, bool silent = false, bool explicitPartition = false)
        {
            PrepareSet(ownership, row, silent);
            Stage(ownership, row, changedField, silent, explicitPartition);
        }

        private void PrepareSet(NeoValueOwnership ownership, MemberValue row, bool silent)
        {
            if (ownership == NeoValueOwnership.Asset)
                throw new InvalidOperationException("Cannot write immutable asset data.");
            Client.ThrowIfUserWrite(ownership);
            Client.CheckDelegateRow(ownership, row);
            if (ownership == NeoValueOwnership.Save && row is NullMemberValue { IsRemoved: true } removal)
                removal.tileEdit ??= Client.AuthoredTileLocation(row.id);
            if (Client.SetRemovals is not null)
                ObserveSetRemoval(row.id);
            Client.ThrowIfDepartedWrite(row.id);
            Client.ThrowIfConstantWrite(row.id);
            if (!silent)
                NeoScript.NSGetterEvaluator.InvalidateStoredEquality(Client, ownership, row.id, row);
        }

        // A detached graph assigns every row a new id, including clone fields.
        // No previous write, equality index or departed handle can refer to it.
        internal void StagePlacementRow(NeoValueOwnership ownership, MemberValue row)
        {
            if (ownership is not (NeoValueOwnership.Save or NeoValueOwnership.Session) || row is DelegateMemberValue or ActionMemberValue)
            {
                Set(ownership, row, explicitPartition: true);
                return;
            }
            Stage(ownership, row, null, silent: false, explicitPartition: true);
        }

        internal enum LeafStage
        {
            None, Replacement, Script, Held
        }

        private void Stage(NeoValueOwnership ownership, MemberValue row, string? changedField, bool silent,
            bool explicitPartition, LeafStage leaf = LeafStage.None)
        {
            var key = (ownership, row.id);
            Record(key);
            Restage(key, row, alreadyHeld: leaf == LeafStage.Held);
            if (leaf != LeafStage.None)
                leafStages++;
            var previous = Options(key);
            SetOptions(key, new RowOptions(changedField, silent, explicitPartition || previous.ExplicitPartition,
                visibleLeaf: HeldBy != null && (leaf is LeafStage.Script or LeafStage.Held
                    || leaf == LeafStage.Replacement && StagesOnlyLeaves),
                movedAs: previous.MovedAs));
        }

        /// <summary>
        /// Notes that a saved object moves to <paramref name="member"/>'s slot
        /// in another partition, so the commit stamps the rows it owns.
        /// </summary>
        internal void MoveSaved(NeoValueOwnership ownership, string id, Member? member)
        {
            var key = (ownership, id);
            Record(key);
            var options = Options(key);
            SetOptions(key, new RowOptions(options.ChangedField, options.Silent, options.ExplicitPartition, options.VisibleLeaf, member));
        }

        /// <summary>
        /// A script leaf passed the independent write checks before staging,
        /// even if the plan also edits a collection. A general replacement
        /// may depend on earlier structural edits. Later edits to other ids
        /// do not invalidate a visible leaf. Restaging it replaces the flag.
        /// A transferred leaf was already checked and touched.
        /// </summary>
        internal void SetLeaf(NeoValueOwnership ownership, MemberValue row, string? changedField, LeafStage leaf)
        {
            if (leaf != LeafStage.Held)
                PrepareSet(ownership, row, silent: false);
            Stage(ownership, row, changedField, silent: false, explicitPartition: false, leaf);
        }

        /// <summary>
        /// Whether every row this plan staged came through <see cref="SetLeaf"/>
        /// and nothing else changed what it commits. Every other staging
        /// bumps <see cref="Version"/> without counting as a leaf.
        /// </summary>
        internal bool StagesOnlyLeaves =>
            leafStages == Version && leafStages != 0
            && RequiredSaveFormatRevision is null
            && ListenerMoves is null && LocalSelections is null && ClonedGraphs is null
            && ConstructionBindings is null && nodeBindings is null && ObjectInsertion is null
            && PlacementGridId is null && !ReplacesStaticConstructions;

        internal void SetListenerEntry(NeoValueOwnership ownership, string rootId, string ownerId,
            Dictionary<string, NeoDelegateValue[]>? entry, NeoValueOwnership? scope = null)
        {
            if (ownership == NeoValueOwnership.Asset)
                throw new InvalidOperationException("Cannot write runtime listeners to immutable asset data.");
            Client.ThrowIfUserWrite(ownership);
            var key = (ownership, scope: scope ?? ownership, rootId, ownerId);
            ListenerEntries ??= new();
            if (openCheckpoints != 0)
            {
                bool present = ListenerEntries.TryGetValue(key, out var previous);
                (listenerJournal ??= new()).Add((key, present, previous));
            }
            ListenerEntries[key] = entry;
            Version++;
        }

        internal RowOptions Options((NeoValueOwnership ownership, string id) key) =>
            rowOptions is not null && rowOptions.TryGetValue(key, out var options) ? options : default;

        private void SetOptions((NeoValueOwnership ownership, string id) key, RowOptions options)
        {
            HasExplicitPartitions |= options.ExplicitPartition;
            HasSavedMoves |= options.MovedAs is not null;
            if (options.Silent || options.ExplicitPartition || options.VisibleLeaf || options.ChangedField is not null || options.MovedAs is not null)
                (rowOptions ??= new())[key] = options;
            else
                rowOptions?.Remove(key);
        }

        internal string? ChangedField((NeoValueOwnership ownership, string id) key) => Options(key).ChangedField;

        internal bool HasExplicitPartition((NeoValueOwnership ownership, string id) key) => Options(key).ExplicitPartition;

        /// <summary>Whether a staged row was given its partition rather than inheriting it.</summary>
        internal bool HasExplicitPartitions
        {
            get; private set;
        }

        /// <summary>Whether a <see cref="MoveSaved"/> object's rows still need stamps.</summary>
        internal bool HasSavedMoves
        {
            get; private set;
        }

        /// <summary>The partition of each row that moves with a saved object, once the commit has found them.</summary>
        internal Dictionary<string, string?>? AdoptedPartitions;

        /// <summary>
        /// Whether this plan stages new stamps on rows below a moved object, so
        /// their committed partitions no longer say where they are.
        /// </summary>
        internal bool StagedMoveStamps
        {
            get; set;
        }

        /// <summary>Notes that the rows of every moved object are staged with their stamps.</summary>
        internal void ForgetSavedMoves()
        {
            List<(NeoValueOwnership ownership, string id)>? moved = null;
            foreach (var key in Rows.Keys)
                if (Options(key).MovedAs is not null)
                    (moved ??= new()).Add(key);
            if (moved is not null)
                foreach (var key in moved)
                    MoveSaved(key.ownership, key.id, null);
            HasSavedMoves = false;
            StagedMoveStamps = true;
        }

        internal bool IsSilent((NeoValueOwnership ownership, string id) key) => Options(key).Silent;

        /// <summary>Publish without notifying when a copy changes no value.</summary>
        internal void SilenceRows()
        {
            foreach (var key in Rows.Keys)
            {
                var options = Options(key);
                SetOptions(key, new RowOptions(options.ChangedField, true, options.ExplicitPartition, movedAs: options.MovedAs));
            }
        }

        internal bool TryGetNodeBinding(NeoMember node, [NotNullWhen(true)] out string? valueId)
        {
            valueId = null;
            return nodeBindings?.TryGetValue(node, out valueId) == true;
        }

        internal void BindNode(NeoMember node, string valueId) => (nodeBindings ??= new())[node] = valueId;

        internal IEnumerable<KeyValuePair<NeoMember, string>> NodeBindings =>
            nodeBindings ?? (IEnumerable<KeyValuePair<NeoMember, string>>)Array.Empty<KeyValuePair<NeoMember, string>>();

        internal void RemoveTransferredLeaf(string id)
        {
            var key = (NeoValueOwnership.Session, id);
            if (openCheckpoints != 0 || Client.SetRemovals is not null || Rows.ContainsKey(key))
            {
                Remove(key.Item1, id);
                return;
            }
            Restage(key, null);
        }

        internal void Remove(NeoValueOwnership ownership, string id, bool silent = false)
        {
            if (ownership == NeoValueOwnership.Asset)
                throw new InvalidOperationException("Cannot remove immutable asset data.");
            Client.ThrowIfUserWrite(ownership);
            if (Client.SetRemovals is not null)
                ObserveSetRemoval(id);
            Client.ThrowIfDepartedWrite(id);
            Client.ThrowIfConstantWrite(id);
            var key = (ownership, id);
            Record(key);
            Restage(key, null);
            SetOptions(key, new RowOptions(ChangedField(key), silent, false));
        }

        internal MemberValue? Resolve(NeoValueOwnership ownership, string id)
        {
            if (Rows.TryGetValue((ownership, id), out MemberValue? candidate))
            {
                if (candidate is not null)
                    return candidate.IsRemoved ? null : candidate;
                return Client.TryGetCommittedValue(NeoValueOwnership.Asset, id, out MemberValue? fallback) ? fallback : null;
            }
            if (Client.ReplayAllocation(id) is MemberValue allocation)
                return allocation;
            return Client.ResolveWritePlanFallback(this, ownership, id);
        }

        /// <summary>Whether this plan stages a row at <paramref name="id"/> in any writable store.</summary>
        internal bool WritesRow(string id) =>
            Rows.ContainsKey((NeoValueOwnership.Session, id))
            || Rows.ContainsKey((NeoValueOwnership.Save, id))
            || Rows.ContainsKey((NeoValueOwnership.User, id));

        /// <summary>Whether this plan removes a row at <paramref name="id"/> from any writable store.</summary>
        internal bool RemovesRow(string id) =>
            Removes(NeoValueOwnership.Session, id)
            || Removes(NeoValueOwnership.Save, id)
            || Removes(NeoValueOwnership.User, id);

        private bool Removes(NeoValueOwnership ownership, string id) =>
            Rows.TryGetValue((ownership, id), out MemberValue? row) && row is null or { IsRemoved: true };

        internal bool TryGetWritable(NeoValueOwnership ownership, string id, [NotNullWhen(true)] out MemberValue? row)
        {
            bool observed = false;
            return TryGetWritable(ownership, id, ref observed, out row);
        }

        internal bool TryGetWritable(NeoValueOwnership ownership, string id, ref bool observed, [NotNullWhen(true)] out MemberValue? row)
        {
            if (Rows.TryGetValue((ownership, id), out row))
                return row is not null;
            return Client.TryGetWritableValueBeneath(this, ownership, id, ref observed, out row);
        }

        internal bool TryGetWritable<T>(NeoValueOwnership ownership, string id, [NotNullWhen(true)] out T? row) where T : MemberValue
        {
            bool found = TryGetWritable(ownership, id, out MemberValue? value);
            row = value as T;
            return found && row is not null;
        }

        internal MemberValue? Resolve(string id)
        {
            return FirstWritable(id, out _) ?? Client.ResolveWritePlanGlobalFallback(this, id);
        }

        internal bool TryGet<T>(NeoValueOwnership ownership, string id, [NotNullWhen(true)] out T? row) where T : MemberValue
        {
            row = Resolve(ownership, id) as T;
            return row is not null;
        }

        internal bool TryGet<T>(string id, [NotNullWhen(true)] out T? row) where T : MemberValue
        {
            row = Resolve(id) as T;
            return row is not null;
        }

        internal bool TryGetOwnership(string id, out NeoValueOwnership ownership)
        {
            // Ownership resolution is metadata, like the committed-store path.
            // It must not turn a class reference into a whole-payload read.
            using var metadataReads = Client.SuppressValueReads();
            return FirstWritable(id, out ownership) is not null || Client.TryGetCommittedOwnership(id, out ownership);
        }

        // Reads are tracked by id. A miss in Session followed by a Save
        // or User lookup is still one read of that id.
        private MemberValue? FirstWritable(string id, out NeoValueOwnership ownership)
        {
            bool observed = false;
            ownership = NeoValueOwnership.Session;
            if (TryGetWritable(ownership, id, ref observed, out var row))
                return row;
            ownership = NeoValueOwnership.Save;
            if (TryGetWritable(ownership, id, ref observed, out row))
                return row;
            ownership = NeoValueOwnership.User;
            TryGetWritable(ownership, id, ref observed, out row);
            return row;
        }

        internal IEnumerable<(NeoValueOwnership scope, string id)> CopiedListenerCarriers(string ownerId)
        {
            if (copiedListenerCarriers is null)
            {
                copiedListenerCarriers = new(StringComparer.Ordinal);
                foreach (var row in Rows)
                    IndexCopiedListenerCarrier(row.Key, row.Value, add: true);
            }
            return copiedListenerCarriers.TryGetValue(ownerId, out var roots)
                ? roots : Array.Empty<(NeoValueOwnership, string)>();
        }

        private void IndexCopiedListenerCarrier((NeoValueOwnership scope, string id) key, MemberValue? row, bool add)
        {
            if (copiedListenerCarriers is null || row?.copiedChangeListeners is not { } map)
                return;
            foreach (string ownerId in map.Keys)
            {
                if (!copiedListenerCarriers.TryGetValue(ownerId, out var roots))
                {
                    if (!add)
                        continue;
                    copiedListenerCarriers[ownerId] = roots = new();
                }
                if (add)
                    roots.Add(key);
                else
                {
                    roots.Remove(key);
                    if (roots.Count == 0)
                        copiedListenerCarriers.Remove(ownerId);
                }
            }
        }

        /// <summary>Stages <paramref name="row"/> at <paramref name="key"/>, keeping a built parent index current.</summary>
        private void Restage((NeoValueOwnership ownership, string id) key, MemberValue? row, bool alreadyHeld = false)
        {
            if (HeldBy is not null)
            {
                if (!alreadyHeld)
                    HeldBy.Touch(key.id);
                HeldBy.ObserveContainer(row?.containerId);
            }
            else if (Client.PendingScriptWrites is not null)
                Client.ObserveScriptWrites(key.id);
            if ((parentCandidates is not null || copiedListenerCarriers is not null)
                && Rows.TryGetValue(key, out var previous))
            {
                if (parentCandidates is not null)
                    IndexParentCandidates(key.ownership, previous, add: false);
                IndexCopiedListenerCarrier(key, previous, add: false);
            }
            Rows[key] = row;
            if (changedMembers != null)
                IndexMembership(key.id, row?.containerId);
            if (copiedListenerCarriers is not null)
                IndexCopiedListenerCarrier(key, row, add: true);
            Version++;
            if (parentCandidates is not null)
                IndexParentCandidates(key.ownership, row, add: true);
        }

        /// <summary>
        /// Adds to <paramref name="into"/> the staged rows that may link <paramref name="childId"/>, beyond
        /// the links the client's committed placement index already holds.
        /// Every caller unions these with that index, so a staged row only
        /// contributes the children past its unchanged leading ones: an append
        /// to a long list row indexes one child, not the whole list. Built
        /// once, then kept current as rows stage: a plan that stages many
        /// rows and asks after each would otherwise rebuild it each time.
        /// </summary>
        internal void CollectParentCandidates(string childId, ICollection<string> into)
        {
            if (parentCandidates is null)
            {
                parentCandidates = Client.RentParentIndex();
                foreach (var pair in Rows)
                    IndexParentCandidates(pair.Key.ownership, pair.Value, add: true);
            }
            CollectParents(parentCandidates, childId, into);
        }

        /// <summary>
        /// Whether the staged parent index shows that <paramref name="array"/>,
        /// as this plan stages it, holds <paramref name="childId"/>. False when
        /// the index can't tell.
        /// </summary>
        internal bool IndexesEntry(ArrayMemberValue array, string childId)
        {
            if (parentCandidates is null || !parentCandidates.TryGetValue(childId, out object? parents)
                || !NeoClient.HasPlacementParent(parents, array.id))
                return false;
            // The index names rows by id, so no other store may stage this one.
            bool staged = false;
            foreach (NeoValueOwnership ownership in NeoClient.WritableParentScopes)
                if (Rows.TryGetValue((ownership, array.id), out var row) && row is not null)
                {
                    if (!ReferenceEquals(row, array))
                        return false;
                    staged = true;
                }
            return staged;
        }

        internal static void CollectParents(Dictionary<string, object> parents, string childId, ICollection<string> into)
        {
            if (!parents.TryGetValue(childId, out object? parentOrSet))
                return;
            if (parentOrSet is HashSet<string> parentSet)
            {
                foreach (string parent in parentSet)
                    into.Add(parent);
            }
            else
                into.Add((string)parentOrSet);
        }

        private void IndexParentCandidates(NeoValueOwnership ownership, MemberValue? row, bool add)
        {
            if (row is not ObjectMemberValue and not ArrayMemberValue)
                return;
            IndexParents(parentCandidates!, row, add, Client.IndexedPlacementChildren(ownership, row.id));
        }

        internal void IndexParents(Dictionary<string, object> indexByChild, MemberValue row, bool add, string[]? committed = null)
        {
            // An array row's ids are its children; a record's are collected
            // rather than enumerated, which would cost an enumerator call each.
            string[]? ids = row.comparer is null ? (row as ArrayMemberValue)?.value : null;
            List<string> collected = Client.RentIdList();
            try
            {
                if (ids is null)
                    NeoClient.CollectPlacementChildIds(row, collected);
                int prefix = committed is null ? 0 : NeoClient.SharedPrefix(committed, ids, collected);
                int count = ids?.Length ?? collected.Count;
                for (int index = prefix; index < count; index++)
                {
                    // An id array is indexed directly, not through IReadOnlyList.
                    string child = ids is not null ? ids[index] : collected[index];
                    if (!indexByChild.TryGetValue(child, out object? parents))
                    {
                        if (add)
                            indexByChild[child] = row.id;
                    }
                    else if (parents is HashSet<string> set)
                    {
                        if (add)
                            set.Add(row.id);
                        else
                            set.Remove(row.id);
                    }
                    else if (!string.Equals((string)parents, row.id, StringComparison.Ordinal))
                    {
                        if (add)
                            indexByChild[child] = NeoCollections.Pair((string)parents, row.id, StringComparer.Ordinal);
                    }
                    else if (!add)
                        indexByChild.Remove(child);
                }
            }
            finally
            {
                Client.ReturnIdList(collected);
            }
        }

        /// <summary>Drops the staged parent index, which no caller holds past a lookup, back to the client's pool.</summary>
        internal void ReleaseParentCandidates()
        {
            if (parentCandidates is not null)
                Client.ReturnParentIndex(parentCandidates);
            parentCandidates = null;
        }

        internal IEnumerable<string> ContainerCandidates(string containerId)
        {
            // A detached tree contributes a single membership, at its root.
            // Its empty nested lists need no reverse index over the whole plan.
            if (DetachedMoveVersion == Version && CheckedSessionMove is { } move
                && Rows.TryGetValue((NeoValueOwnership.Save, move.id), out var root)
                && root is not null && root.containerId != containerId)
                return Array.Empty<string>();
            if (ChangesFor(containerId) is not { } changes)
                return Array.Empty<string>();
            return ProposedMembers(containerId, changes.Ids);
        }

        private IEnumerable<string> ProposedMembers(string container, HashSet<string> ids)
        {
            foreach (string id in ids)
                if (Rows.GetValueOrDefault((NeoValueOwnership.Save, id))?.containerId == container
                    || Rows.GetValueOrDefault((NeoValueOwnership.Session, id))?.containerId == container
                    || Rows.GetValueOrDefault((NeoValueOwnership.User, id))?.containerId == container)
                    yield return id;
        }

        internal Dictionary<(NeoValueOwnership ownership, string memberId, TypeBinding construction), string?>? ConstructionBindings;

        private Dictionary<(NeoValueOwnership ownership, string valueId), HashSet<(NeoValueOwnership ownership, string memberId, TypeBinding construction)>>? constructionsByValue;

        private void RemoveConstructionValue((NeoValueOwnership ownership, string memberId, TypeBinding construction) key)
        {
            if (ConstructionBindings!.TryGetValue(key, out var previous) && previous is not null
                && constructionsByValue!.TryGetValue((key.ownership, previous), out var owners))
            {
                owners.Remove(key);
                if (owners.Count == 0)
                    constructionsByValue.Remove((key.ownership, previous));
            }
        }

        private void AddConstructionValue((NeoValueOwnership ownership, string memberId, TypeBinding construction) key, string? valueId)
        {
            if (valueId is null)
                return;
            constructionsByValue ??= new();
            if (!constructionsByValue.TryGetValue((key.ownership, valueId), out var owners))
                constructionsByValue[(key.ownership, valueId)] = owners = new();
            owners.Add(key);
        }

        internal NeoStaticConstruction? ConstructionOfValue(NeoValueOwnership ownership, string valueId)
        {
            if (constructionsByValue?.TryGetValue((ownership, valueId), out var owners) == true)
                foreach (var key in owners)
                    return new NeoStaticConstruction { memberId = key.memberId, construction = key.construction, value = valueId };
            return null;
        }

        internal bool ReplacesStaticConstructions;
        internal List<NeoStaticConstruction>? StaticConstructionSnapshot;

        internal void BindConstruction(NeoValueOwnership ownership, string memberId, TypeBinding construction, string? valueId)
        {
            Client.ThrowIfUserWrite(ownership);
            Version++;
            var key = (ownership, memberId, NeoInterfaceDispatch.Identity(construction));
            ConstructionBindings ??= new();
            if (openCheckpoints > 0)
            {
                bool present = ConstructionBindings.TryGetValue(key, out string? previous);
                (constructionJournal ??= new()).Add((key, present, previous));
            }
            RemoveConstructionValue(key);
            ConstructionBindings[key] = valueId;
            AddConstructionValue(key, valueId);
        }

        internal void Bind(NeoValueOwnership ownership, string memberId, bool present, string? valueId)
        {
            Client.ThrowIfUserWrite(ownership);
            Version++;
            (bindings ??= new())[(ownership, memberId)] = (present, valueId);
        }

        internal void AfterNotifications(Action callback) => afterNotifications.Add(callback);
        internal void AfterNotifications(INeoPlanCallback callback) => afterNotifications.Add(callback);

        /// <summary>
        /// Marks <paramref name="node"/> as the collection mutator behind this
        /// plan: it publishes one precise change itself, so its row change
        /// must not raise a second, unknown one.
        /// </summary>
        internal void ReportsOwnChange(NeoMember node)
        {
            if (reportingNode is null)
                reportingNode = node;
            else if (!IsReportingOwnChange(node))
                (moreReportingNodes ??= new List<NeoMember>()).Add(node);
        }

        internal bool IsReportingOwnChange(NeoMember node)
        {
            if (ReferenceEquals(reportingNode, node))
                return true;
            if (moreReportingNodes is not null)
                for (int index = 0; index < moreReportingNodes.Count; index++)
                    if (ReferenceEquals(moreReportingNodes[index], node))
                        return true;
            return false;
        }

        /// <summary>
        /// The member of the reporting node bound to row <paramref name="valueId"/>:
        /// a collection mutator knows its own member, which spares inferring it.
        /// </summary>
        internal Member? ReportingMember(string valueId)
        {
            if (reportingNode is null)
                return null;
            if ((reportingNode.overrideValueId ?? reportingNode.value?.id) == valueId)
                return reportingNode.member;
            if (moreReportingNodes is not null)
                for (int index = 0; index < moreReportingNodes.Count; index++)
                {
                    NeoMember node = moreReportingNodes[index];
                    if ((node.overrideValueId ?? node.value?.id) == valueId)
                        return node.member;
                }
            return null;
        }

        // Only real writable-store installation sets this; candidate replay does not.
        internal bool Installed
        {
            get; private set;
        }
        internal void MarkInstalled() => Installed = true;

        internal void NotifyCompleted() => afterNotifications.Run(this);
        internal void AfterDetach(NeoScript.NeoScriptAllocationTracker tracker, string id,
            NeoValueOwnership scope, Member member, bool tombstone) =>
            afterCommit.AddDetach(tracker, id, scope, member, tombstone);

        internal void AfterCommit(Action callback) => afterCommit.Add(callback);

        internal int AfterCommitCount => afterCommit.Count;

        /// <summary>
        /// Forgets what validation prepared: the after-commit callbacks it
        /// registered from <paramref name="callbacksFrom"/> up to
        /// <paramref name="callbacksTo"/>, and the answers it cached. A hook
        /// that changed the plan's inputs made them stale, and the next
        /// validation prepares them again from the current rows. Both counts
        /// come from <see cref="AfterCommitCount"/> during the same pass.
        /// </summary>
        internal void DiscardValidation(int callbacksFrom, int callbacksTo)
        {
            afterCommit.RemoveRange(callbacksFrom, callbacksTo);
            DiscardValidation();
        }

        /// <summary>Forgets the answers validation cached on the plan.</summary>
        internal void DiscardValidation()
        {
            ValidatedObjectRemovalGrid = null;
            RemovedObjectEntries = null;
            ValidatedObjectSlot = null;
            ValidatedObjectRefreshes = null;
            ValidatedTileConversions = null;
            PreparedObjectLayers = null;
            PreparedTileLayers = null;
        }
        internal void RefreshAfterCommit(NeoMemberList list) => afterCommit.Add(list);
        internal void NotifyCommitted() => afterCommit.Run(this);
        internal void RecordReplacement(NeoValueOwnership scope, string id) => afterCommit.AddReplacement(scope, id);

        internal void Commit() => Client.CommitWritePlan(this);

        /// <summary>
        /// Callbacks in the order added: an <see cref="Action"/> or an
        /// <see cref="INeoPlanCallback"/>. Most plans add one, which needs no list.
        /// </summary>
        private struct Callbacks
        {
            private readonly struct Entry
            {
                internal readonly object? Callback;
                internal readonly NeoValueOwnership Scope;
                internal readonly string? Id;
                internal bool IsEmpty => Callback is null && Id is null;
                private readonly Member? detachedMember;
                private readonly bool tombstone;
                internal Entry(NeoScript.NeoScriptAllocationTracker tracker, string id, NeoValueOwnership scope, Member member, bool tombstone)
                {
                    Callback = tracker;
                    Scope = scope;
                    Id = id;
                    detachedMember = member;
                    this.tombstone = tombstone;
                }
                internal Entry(object callback) : this()
                {
                    Callback = callback;
                    Scope = default;
                    Id = null;
                }
                internal Entry(NeoValueOwnership scope, string replacementId) : this()
                {
                    Callback = null;
                    Scope = scope;
                    Id = replacementId;
                }
                internal void Invoke(NeoWritePlan plan)
                {
                    if (Callback is NeoScript.NeoScriptAllocationTracker tracker)
                        tracker.Detached(Id!, Scope, detachedMember!, tombstone);
                    else if (Id is not null)
                        plan.Client.RecordListenerReplacement(Scope, Id);
                    else if (Callback is NeoMemberList list)
                        list.RefreshList(plan);
                    else if (Callback is Action action)
                        action();
                    else
                        ((INeoPlanCallback)Callback!).Run();
                }
            }
            private Entry first;
            private List<Entry>? rest;
            internal readonly int Count => first.IsEmpty ? 0 : 1 + (rest?.Count ?? 0);
            internal void Clear()
            {
                first = default;
                rest?.Clear();
            }

            internal void Truncate(int count)
            {
                if (count == 0)
                {
                    first = default;
                    rest = null;
                }
                else
                    rest?.RemoveRange(count - 1, rest.Count - (count - 1));
            }
            private void Add(Entry entry)
            {
                if (first.IsEmpty)
                    first = entry;
                else
                    (rest ??= new List<Entry>()).Add(entry);
            }
            internal void Add(object callback) => Add(new Entry(callback));

            // Removes the entries at positions from (inclusive) to to (exclusive).
            internal void RemoveRange(int from, int to)
            {
                if (to <= from)
                    return;
                if (from > 0)
                {
                    rest!.RemoveRange(from - 1, to - from);
                    return;
                }
                rest?.RemoveRange(0, to - 1);
                if (rest is { Count: > 0 })
                {
                    first = rest[0];
                    rest.RemoveAt(0);
                }
                else
                    first = default;
            }
            internal void AddDetach(NeoScript.NeoScriptAllocationTracker tracker, string id, NeoValueOwnership scope, Member member, bool tombstone) =>
                Add(new Entry(tracker, id, scope, member, tombstone));
            internal void AddReplacement(NeoValueOwnership scope, string id) => Add(new Entry(scope, id));
            internal readonly void Run(NeoWritePlan plan)
            {
                // Constructor/default installation may add the first listeners
                // after an earlier replacement was staged. Capture replacement
                // intent only once every ordinary commit callback has published.
                try
                {
                    if (first.Callback is not null)
                        first.Invoke(plan);
                    if (rest is not null)
                        foreach (var entry in rest)
                            if (entry.Callback is not null)
                                entry.Invoke(plan);
                }
                finally
                {
                    // Rows are committed even if a callback fails. Preserve their
                    // replacement notifications as EndChangeBatch drains in finally.
                    if (first.Callback is null && first.Id is not null)
                        first.Invoke(plan);
                    if (rest is not null)
                        foreach (var entry in rest)
                            if (entry.Callback is null && entry.Id is not null)
                                entry.Invoke(plan);
                }
            }
        }

    }

    /// <summary>Plan work that carries its own state, so it needs no closure and delegate.</summary>
    internal interface INeoPlanCallback
    {
        void Run();
    }
}

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
#if NEO_COMPOSE_PROFILING
        private static readonly Unity.Profiling.ProfilerMarker CommitWriteMarker = new("NeoCompose.Write.Commit");
#endif
        internal long WriteRevision
        {
            get; private set;
        }

        // The revision of the latest write a prepared plan conflicts with. A
        // held script batch's commits don't count: a plan that reads or
        // writes a row the batch stages commits it first.
        private long foreignWriteRevision;

        internal NeoWritePlan? SpareImmediatePlan;
        // A world edit retires its detached roots together. Keep that capacity
        // across the smaller writes which build the next transaction.
        internal NeoWritePlan? SpareRemovalPlan;
        internal bool CanReturnImmediatePlan => containerNotificationSuspensions == 0 && candidateReplay == null
            && candidateReadPlan == null && preparedVariant == null && staticInitializationPlans.Count == 0;

        private NeoWritePlan? currentCandidateReadPlan;
        private NeoWritePlan? candidateReadPlan
        {
            get => currentCandidateReadPlan;
            set => SetReadScope(ref currentCandidateReadPlan, value);
        }
        internal MemberValue? ResolveWritePlanGlobalFallback(NeoWritePlan plan, string id)
        {
            if (candidateReadPlan is not null && !ReferenceEquals(candidateReadPlan, plan))
                return candidateReadPlan.Resolve(id);
            if (data.values.TryGetValue(id, out var asset))
                return asset;
            return TryResolveVirtualValue(id, out var virtualRow) ? virtualRow : null;
        }

        internal MemberValue? ResolveWritePlanFallback(NeoWritePlan plan, NeoValueOwnership ownership, string id)
        {
            if (candidateReadPlan is not null && !ReferenceEquals(candidateReadPlan, plan))
                return candidateReadPlan.Resolve(ownership, id);
            return TryGetCommittedOverlaidValue(ownership, id, out MemberValue? row) ? row : null;
        }

        /// <summary>
        /// The pending write a clone or import joins. A candidate replay's own
        /// plan is not one: a fresh plan commits through CandidateReplay.Apply,
        /// which keeps a replay's rows as reclaimable allocations.
        /// </summary>
        internal NeoWritePlan? EnclosingWritePlan =>
            candidateReadPlan is { } plan && !ReferenceEquals(plan, candidateReplay?.Plan) ? plan : null;

        internal CandidateReadScope ReadCandidate(NeoWritePlan plan)
        {
            NeoWritePlan? previous = candidateReadPlan;
            candidateReadPlan = plan;
            return new CandidateReadScope(this, previous);
        }

        /// <summary>
        /// Reads committed rows while a candidate scope is open: suspends the
        /// candidate plan, its constructor replay and in-flight construction
        /// defaults, each of which would otherwise answer reads.
        /// </summary>
        internal CommittedReadScope ReadCommitted()
        {
            var scope = new CommittedReadScope(this);
            candidateReadPlan = null;
            candidateReplay = null;
            replayDefaultGraph = null;
            return scope;
        }

        internal readonly struct CommittedReadScope : IDisposable
        {
            private readonly NeoClient client;
            private readonly NeoWritePlan? plan;
            private readonly CandidateReplay? replay;
            private readonly ReplayDefaultGraph? defaults;

            internal CommittedReadScope(NeoClient client)
            {
                this.client = client;
                plan = client.candidateReadPlan;
                replay = client.candidateReplay;
                defaults = client.replayDefaultGraph;
            }

            public void Dispose()
            {
                client.candidateReadPlan = plan;
                client.candidateReplay = replay;
                client.replayDefaultGraph = defaults;
            }
        }

        /// <summary>Restores the previous candidate plan; a struct, so a scope allocates nothing.</summary>
        internal readonly struct CandidateReadScope : IDisposable
        {
            private readonly NeoClient client;
            private readonly NeoWritePlan? previous;

            internal CandidateReadScope(NeoClient client, NeoWritePlan? previous)
            {
                this.client = client;
                this.previous = previous;
            }

            public void Dispose() => client.candidateReadPlan = previous;
        }

        internal event Action<IReadOnlyCollection<(NeoValueOwnership ownership, string valueId)>, NeoWritePlan>? OnWritableValuesPublished;
        internal event Action<IReadOnlyCollection<(NeoValueOwnership ownership, string valueId)>>? OnWritableValuesChanged;

        private static bool WritesAnyChild(NeoWritePlan plan, NeoValueOwnership ownership, ObjectMemberValue parentRow)
        {
            foreach (string childId in parentRow.value!.Values)
                if (plan.Rows.ContainsKey((ownership, childId)))
                    return true;
            return false;
        }

        private readonly List<(NeoValueOwnership scope, MemberValue? before, MemberValue? after)> commitListenerRowsScratch = new();
        private bool commitScratchInUse;
        private readonly List<NeoWriteBatch.HeldLeaf> commitLeavesScratch = new();
        private readonly HashSet<(NeoValueOwnership ownership, string valueId)> commitChangedScratch = new();
        private readonly Dictionary<(NeoValueOwnership ownership, string id), string> commitOldContainersScratch = new();
        private readonly HashSet<(NeoValueOwnership ownership, string id)> commitSameMembershipScratch = new();

        // Staging dependencies can grow the plan. Remember only the roots
        // with arguments, usually just one, before visiting any of them.
        private void StageConstructorDependencies(NeoWritePlan plan)
        {
            ObjectMemberValue? first = null;
            List<ObjectMemberValue>? others = null;
            foreach (var pair in plan.Rows)
            {
                if (pair.Key.ownership != PersistedOwnership
                    || pair.Value is not ObjectMemberValue { constructorArgs: { Count: > 0 } } root)
                    continue;
                if (first is null)
                    first = root;
                else
                    (others ??= new()).Add(root);
            }
            if (first is not null)
                StageConstructorDependencies(plan, first);
            if (others is not null)
                foreach (var root in others)
                    StageConstructorDependencies(plan, root);
        }

        // A leaf override can live in a nested component. Only follow
        // declared ownership through plain records in this same expansion.
        // Tiles anywhere on this path require full placement validation.
        private bool WithinObject(VirtualClassPlacement field)
        {
            string root = field.rootId;
            for (int depth = 0; field.parentValueId != root; depth++)
            {
                if (depth >= 16 || !rowIndex.TryGetValue(field.parentValueId, out var parent)
                    || parent.row is not ObjectMemberValue { classId: string type }
                    || WorldKinds(type).Length != 0 || saveData.values.ContainsKey(field.parentValueId)
                    || parent.placement is not { } next
                    || next.rootId != root || next.ownership != NeoValueOwnership.Save)
                    return false;
                field = next;
            }
            return true;
        }

        // A first numeric or boolean override of a plain field cannot displace an
        // ownership graph. Its only new state is the pin in the save.
        internal bool TryPinScalar(NeoValueNode? node, string parent, MemberValue next)
        {
            const NeoValueOwnership scope = NeoValueOwnership.Save;
            if (!CanPinScalar(node, parent, next))
                return false;
            if (CanHoldScriptWrites)
            {
                CheckRowWrite(scope, next);
                HoldScriptWrites().HoldLeaf(scope, next, null);
                return true;
            }
            // The only underlying row is a virtual default. No authored or
            // stored row supplies membership or outgoing links.
            StoreWritableValue(scope, next, node, fresh: true);
            PersistedData.updatedAt = next.updatedAt;
            foreignWriteRevision = ++WriteRevision;
            InvalidateGetterMemoForRow(next.id);
            NotifyWritableValueChanged(scope, next.id, membershipChanged: false, node: node);
            return true;
        }

        private bool CanPinScalar(NeoValueNode? node, string? parent, MemberValue next)
        {
            const NeoValueOwnership scope = NeoValueOwnership.Save;
            if (worldDepth == 0 || !ReadsWithoutCapture || hasListenerSources || !CommitsLeavesDirectly)
                return false;
            MemberValue? inherited = node == null
                ? PrivateDefault(scope, next.id, rowIndex.GetValueOrDefault(next.id))
                : node.live && node.id == next.id && node.virtualOwnership == scope && node.session == null
                    && node.user == null && node.save == null && node.Asset(data) == null ? node.virtualRow : null;
            return inherited is { containerId: null } previous && IsPlainScalar(previous)
                && IsPlainScalar(next) && previous.GetType() == next.GetType()
                && !HasLeafMetadata(next) && next.mapKey == previous.mapKey
                && next.classId == previous.classId
                && TryCommittedPlacement(next.id, out var field) && (parent == null || field.parentValueId == parent)
                && field.ownership == scope && field.parentOwnership == scope && WithinObject(field)
                && saveData.values.TryGetValue(field.rootId, out var root) && HasWorldKind(root.classId, "object")
                && (field.parentValueId != field.rootId && ReadPrivateDefault(scope, field.parentValueId) != null
                    || TryGetValueOwnership(field.parentValueId, out var parentOwnership) && parentOwnership == scope)
                && next.containerId == null && !PlacementGraphReads(next.id) && !virtualFootprintByRoot.ContainsKey(next.id);
        }

        private bool TryWorldEdit(NeoWritePlan plan)
        {
            if (worldDepth == 0 || !ReadsUnobserved || hasListenerSources || plan.Rows.Count != 1 || plan.Bindings.Count != 0
                || plan.BaseRevision != WriteRevision || !CommitsLeavesDirectly
                || plan.HeldBy != null || plan.LocalSelections != null || plan.ListenerEntries != null
                || plan.ListenerMoves != null || plan.ConstructionBindings != null || plan.ObjectInsertion != null)
                return false;
            var cursor = plan.Rows.GetEnumerator();
            cursor.MoveNext();
            var entry = cursor.Current;
            if (entry.Key.ownership != NeoValueOwnership.Save || plan.IsSilent(entry.Key) || entry.Value is not { } row || row.IsRemoved)
                return false;
            NeoTileGridLookupCache.SingleRemoval removal = default;
            bool detach = plan.DetachedObjects is { Count: > 0 };
            // A lookup stores selected ids, never owned entries. Require the
            // committed slot to agree before treating an array as a leaf.
            if (!detach && (!plan.StagesOnlyLeaves || row.containerId != null
                || !TryCommittedPlacement(row.id, out var field)
                || (row is not NumberMemberValue && !(row is ArrayMemberValue && field.member is LookupMember))
                || field.ownership != NeoValueOwnership.Save || !WithinObject(field)
                || !saveData.values.TryGetValue(field.rootId, out var parent) || !HasWorldKind(parent.classId, "object")
                || PlacementGraphReads(row.id)))
                return false;
            if (!TryGetValue(NeoValueOwnership.Save, row.id, out MemberValue? previous) || previous.GetType() != row.GetType())
                return false;
            if (detach)
            {
                if (previous.containerId == null || HasUnloadHook(row.id) || previous is not ObjectMemberValue prior || row is not ObjectMemberValue next
                    || !ReferenceEquals(prior.Materialized, next.Materialized) || values.ContainsKey(row.id)
                    || !Detaches(plan, row.id, row) || row.containerId != null
                    || previous.classId != row.classId || previous.mapKey != row.mapKey)
                    return false;
                bool known = false;
                if (IndexedGridOf(row.id, out _) is string grid &&
                    (plan.PlacementGridId == null || plan.PlacementGridId == grid))
                    known = gridLookupCaches[grid].DetachOne(plan, row.id, previous.containerId, out removal);
                if (!known)
                    using (ReadCandidate(plan))
                        if (!TryValidateCachedObjectRemoval(plan))
                            return false;
            }
            else if (previous.containerId != null || previous.IsRemoved || previous.classId != row.classId
                || previous.sourceValueId != row.sourceValueId || previous.comparer != null || row.comparer != null)
                return false;
            else if (!plan.HasExplicitPartition(entry.Key))
                StampMapKeyForWrite(NeoValueOwnership.Save, row);
            // A membership-only edit preserves fields, listeners and the ownership
            // graph. Update the two membership indexes and keep the other bindings.
            bool unlink = detach && ReferenceEquals(previous, plan.DetachedSource)
                && ReferenceEquals(plan.DetachedObjects!.GetValueOrDefault(row.id), row)
                && row.containerId == null && previous.containerId != null
                && saveData.values.TryGetValue(row.id, out var saved) && ReferenceEquals(saved, previous)
                && saveContainerByRow.TryGetValue(row.id, out var container) && container == previous.containerId;
            return InstallWorldEdit(plan, row, previous, removal, unlink, detach, plan.ChangedField(entry.Key));
        }

        internal bool TryDetachLive(NeoWritePlan plan, NeoTileGridLookupCache cache, NeoMemberListWritable list,
            string id, NeoScript.NSGetterEvaluator.Context context)
        {
            const NeoValueOwnership save = NeoValueOwnership.Save;
            if (worldDepth == 0 || !ReadsUnobserved || !CommitsLeavesDirectly || hasListenerSources
                || scriptWriteBatch != null || SetRemovals != null || !ReferenceEquals(ActiveScriptContext, context)
                || context.allocationTracker.ActiveExecutionCount == 0 || list.ownership != save || ChildOwnership(list.EntryMember, save) != save
                || list.value?.id is not string listId || !cache.CanCoalesce || OnWritableValueChanged != null
                || containerNotificationSuspensions != 0 || !CanDeferMembershipChange(list)
                || ExistingValueNode(id) is not { live: true, session: null, save: ObjectMemberValue { IsRemoved: false } previous }
                || previous.containerId != listId || !saveContainerByRow.TryGetValue(id, out var parent) || parent != listId
                || values.ContainsKey(id) || NeoScript.NSGetterEvaluator.ObservesEquality(this, save, id)
                || NeoScript.NSGetterEvaluator.ObservesEquality(this, save, listId)
                || !NeoScript.NSGetterEvaluator.HasClassAliases(context, save, id) || HasUnloadHook(id) || !cache.DetachOne(plan, id, listId, out var removal))
                return false;
            ThrowIfUserWrite(save);
            ThrowIfDepartedWrite(id);
            ThrowIfConstantWrite(id);
            var row = previous.WithContainer(null);
            plan.DetachedList = list;
            plan.RemovingLayerEntries = true;
            plan.AfterDetach(context.allocationTracker, id, save, list.EntryMember, false);
            return InstallWorldEdit(plan, row, previous, removal, true, true, null);
        }

        private bool InstallWorldEdit(NeoWritePlan plan, MemberValue row, MemberValue previous,
            NeoTileGridLookupCache.SingleRemoval removal, bool unlink, bool detach, string? changedField)
        {
            if (unlink)
            {
                saveData.values[row.id] = row;
                ForgetMembership(row.id);
                saveContainerByRow.Remove(row.id);
                saveEntriesByContainer[previous.containerId!].Remove(row.id);
                NoteEffectRowChange(NeoValueOwnership.Save, row.id, row);
                SyncStoredValueNode(NeoValueOwnership.Save, row, null);
            }
            else
            {
                StoreWritableValue(NeoValueOwnership.Save, row);
            }
            PersistedData.updatedAt = NeoTimestamp.Now();
            plan.MarkInstalled();
            WriteRevision++;
            foreignWriteRevision = WriteRevision;
            InvalidateGetterMemoForRow(row.id);
            if (detach)
            {
                plan.DetachedRow = row;
                InvalidateGetterMemoForRow(previous.containerId!, containerChange: true);
            }
            plan.NotifyCommitted();
            removal.Publish(plan);
            NotifyWritableValueChanged(NeoValueOwnership.Save, row.id, changedField, membershipChanged: false, plan: plan);
            if (unlink && OnWritableValueChanged == null && containerNotificationSuspensions == 0
                && plan.DetachedList is { } list && list.value?.id == previous.containerId && CanDeferMembershipChange(list))
            {
                RefreshSharedEvaluationRow(NeoValueOwnership.Save, previous.containerId!, plan);
                list.DeferMembershipChange();
            }
            else if (detach)
                RaiseContainerChanged(NeoValueOwnership.Save, previous.containerId!, plan);
            plan.NotifyCompleted();
            return true;
        }

        internal void CommitWritePlan(NeoWritePlan plan)
        {
            bool held = scriptWriteBatch is not null;
            if (held)
                commitsUnderScriptBatch++;
            try
            {
                if (TryWorldEdit(plan) || TryCommitLeaves(plan) || TryCommitPreparedPlan(plan))
                    return;
            }
            catch
            {
                if (!plan.Installed)
                    plan.LocalSelections?.Discard();
                throw;
            }
            finally
            {
                if (held)
                    commitsUnderScriptBatch--;
            }

            // Validation found work outside the private root. The speculative
            // candidate has been disposed. Settle earlier edits and prepare a
            // fresh plan against the resulting store, with the same root id.
            CommitScriptWrites();
            CommitVariantRoot(plan.NewVariant!, reusable: true, recipe: null);
        }

        // Check before letting earlier writes stay pending and again at
        // installation. A publication observer must see both writes in order.
        private bool CanInstallScriptAllocation => preparedVariant == null && CanHoldScriptWrites
            && CommitsLeavesDirectly && OnWritableValuesPublished == null && OnWritableValuesChanged == null;

        // A script allocation has a fresh private id. Its first expansion
        // has already been validated. No earlier row, grid or listener can
        // observe those ids until the script hands the object to an owner.
        // Only that publication changes the revision of existing readers.
        private bool InstallScriptAllocation(NeoWritePlan plan, CandidateReplay? candidate)
        {
            if (plan.NewVariant is not { } root || !CanInstallScriptAllocation
                || candidate is not { FreshVariant: true }
                || plan.Bindings.Count != 0 || plan.ConstructionBindings != null || plan.ListenerEntries != null
                || plan.ListenerMoves != null || plan.LocalSelections != null || plan.RequiredSaveFormatRevision != null
                || candidate.ConstructionDefaults.Count != 0 || candidate.ListenerDefaults.Count != 0
                || !plan.IsSilent((NeoValueOwnership.Session, root.id)))
                return false;
            try
            {
                StoreWritableValue(NeoValueOwnership.Session, root, fresh: true);
                plan.MarkInstalled();
                foreach (var expansion in candidate.Expansions.Values)
                {
                    InstallVirtualExpansion(expansion, includeNested: false, fresh: true);
                    RecycleExpansion(expansion);
                }
                plan.NotifyCommitted();
                plan.NotifyCompleted();
                return true;
            }
            finally
            {
                plan.ReleaseParentCandidates();
            }
        }

        // False only for a snapshot restore that requires ordinary publication.
        private bool TryCommitPreparedPlan(NeoWritePlan plan)
        {
#if NEO_COMPOSE_PROFILING
            using var marker = CommitWriteMarker.Auto();
#endif
            plan.LocalSelections?.Prepare();
            ValidateReplayDefaultWrites(plan);
            if (nestedConstructedRows is not null)
                foreach (var key in plan.Rows.Keys)
                    if (nestedConstructedRows.TryGetValue(key.id, out var producer)
                        && !ReferenceEquals(producer, nestedConstructorCapture))
                        producer.HasExternalWrites = true;
            if (plan.Bindings.Count != 0 || plan.ConstructionBindings?.Count > 0)
                for (var scope = nestedConstructorCapture; scope is not null; scope = scope.Parent)
                    scope.HasExternalWrites = true;
            if (nestedConstructorCapture is not null)
                foreach (var key in plan.Rows.Keys)
                {
                    bool exists = ResolveValueRow(key.id) is not null;
                    for (var scope = nestedConstructorCapture; scope is not null; scope = scope.Parent)
                    {
                        if (!exists)
                            scope.Allocations.Add(key.id);
                        else if (!scope.Allocations.Contains(key.id))
                            scope.HasExternalWrites = true;
                    }
                }
            if (replayAllocationScope is not null && candidateReplay is null)
                foreach (var pair in plan.Rows)
                    if (pair.Key.ownership == NeoValueOwnership.Session && pair.Value is not null
                        && !sessionData.values.ContainsKey(pair.Key.id))
                        RecordReplayAllocation(pair.Key.id);
            AttributeMutableWrites(plan);
            if (candidateReplay is not null)
            {
                StageAdoptedPartitions(plan);
                candidateReplay.Apply(plan);
                return true;
            }
            if (!ReferenceEquals(plan.Client, this))
                throw new ArgumentException("Write plan belongs to another client.", nameof(plan));
            StageConstructorDependencies(plan);
            foreach (var pair in plan.Rows)
                if (pair.Value is not null && !plan.HasExplicitPartition(pair.Key))
                    StampMapKeyForWrite(pair.Key.ownership, pair.Value);

            if (plan.BaseRevision < foreignWriteRevision)
                throw new InvalidOperationException("The data graph changed while this write was being prepared.");
            // An unsupported revision fails before anything commits.
            NeoSaveFormat.RequireSupported(plan.RequiredSaveFormatRevision);
            bool holdingGetters = false;
            try
            {
                while (true)
                {
                    // Loading a grid can change what a moved object owns.
                    PrepareAdoptedPartitions(plan);
                    using var candidate = ValidatePreparedWrite(plan, ref holdingGetters, out bool isolated, out bool retry, out var listeners);
                    if (retry)
                    {
                        if (neededPartition is not null)
                            LoadPartitionBeforeWrite(plan, ref holdingGetters);
                        plan.Rebase();
                        continue;
                    }
                    if (plan.BaseRevision < foreignWriteRevision)
                        throw new InvalidOperationException("The data graph changed during candidate validation.");
                    return InstallValidatedPlan(plan, candidate, isolated, listeners);
                }
            }
            finally
            {
                if (holdingGetters)
                    ReleaseGetterChanges();
            }
        }

        /// <summary>
        /// Loads the grid a write needs. Effects of the grid's objects wait
        /// until the write commits. A change handler or load hook runs now,
        /// and the write can't replace a row that one of them changed.
        /// </summary>
        private void LoadPartitionBeforeWrite(NeoWritePlan plan, ref bool holdingGetters)
        {
            var stored = new List<(NeoValueOwnership store, string id, MemberValue? row, int fields)>(plan.Rows.Count);
            foreach (var (store, id) in plan.Rows.Keys)
            {
                var (row, fields) = Stored(store, id);
                stored.Add((store, id, row, fields));
            }
            if (!holdingGetters)
            {
                HoldGetterChanges();
                holdingGetters = true;
            }
            LoadNeededPartition();
            foreach (var (store, id, row, fields) in stored)
                if (Stored(store, id) != (row, fields))
                    throw new InvalidOperationException($"Value '{id}' changed while the grid this write needs was loading.");

            // A private object can gain fields in place.
            (MemberValue? row, int fields) Stored(NeoValueOwnership store, string id)
            {
                MemberValue? row = GetWritableStore(store).values.GetValueOrDefault(id);
                return (row, (row as ObjectMemberValue)?.StoredCount ?? 0);
            }
        }

        private bool InstallValidatedPlan(NeoWritePlan plan, CandidateReplay? preparedExpansions, bool isolatedPlacement,
            Dictionary<(NeoValueOwnership ownership, NeoValueOwnership scope, string rootId), NeoChangeListenerMap>? preparedListeners)
        {
            if (preparedListeners == null && InstallScriptAllocation(plan, preparedExpansions))
                return true;
            if (plan.VariantRecipe != null)
            {
                plan.ReleaseParentCandidates();
                return false;
            }
            // An isolated placement either creates private rows or changes
            // their store. Neither case replaces an existing destination row.
            if (!isolatedPlacement)
                foreach (var row in plan.Rows)
                    if (row.Value is not null && TryGetCommittedOwnership(row.Key.id, out var previousOwnership)
                        && previousOwnership == row.Key.ownership
                        && ReplayRowsEqual(PreviousReplayRow(row.Key.id), row.Value))
                        (plan.UnchangedValueIds ??= new()).Add(row.Key.id);
            // Notifications can commit again before this commit returns, so
            // the scratch sets serve only the outermost commit.
            bool pooledScratch = !commitScratchInUse;
            commitScratchInUse = true;
            var listenerRows = pooledScratch ? commitListenerRowsScratch : new List<(NeoValueOwnership scope, MemberValue? before, MemberValue? after)>();
            HashSet<(NeoValueOwnership ownership, string valueId)> changed = pooledScratch ? commitChangedScratch : new();
            Dictionary<(NeoValueOwnership ownership, string id), string> oldContainers = pooledScratch ? commitOldContainersScratch : new();
            // Rows that stay live in the same container. Their list wrappers
            // hear about them through the row's own id, so the container
            // itself did not change.
            HashSet<(NeoValueOwnership ownership, string id)> sameMembership = pooledScratch ? commitSameMembershipScratch : new();
            bool batched = false;
            bool held = false;
            bool gridChange = false;
            // Attached save clients hear this commit's User rows once it publishes.
            userFlushHolds++;
            HashSet<(NeoValueOwnership scope, string id)>? renamedOwners = null;
            if (plan.ListenerMoves is not null)
                foreach (var move in plan.ListenerMoves)
                    if (move.Key.id != move.Value.TargetOwnerId)
                        (renamedOwners ??= new()).Add((move.Value.Target, move.Value.TargetOwnerId));
            try
            {
                bool recordListeners = HasListenerMoveWork(plan)
                    || preparedExpansions?.ListenerDefaults.Count > 0
                    || preparedExpansions?.ConstructionDefaults.Count > 0;
                if (recordListeners)
                    foreach (var pair in plan.Rows)
                    {
                        if (plan.IsSilent(pair.Key))
                            continue;
                        TryGetValue(pair.Key.ownership, pair.Key.id, out MemberValue? previous);
                        if (CurrentChangeSource != NeoChangeSource.External
                            || !NeoSemanticJson.MemberRowsEqual(previous, pair.Value, ignoreChangeListeners: true))
                            listenerRows.Add((pair.Key.ownership, previous, pair.Value));
                    }
                foreach (var pair in plan.Rows)
                {
                    if (!isolatedPlacement && TryResolveContainerIdForValueId(pair.Key.id, out string? containerId))
                    {
                        if (pair.Value is { IsRemoved: false } next
                            && TryGetCommittedValue(pair.Key.ownership, pair.Key.id, out MemberValue? previous)
                            && !previous.IsRemoved
                            && previous.containerId == next.containerId)
                            sameMembership.Add(pair.Key);
                        else
                        {
                            oldContainers[pair.Key] = containerId!;
                            changed.Add((pair.Key.ownership, containerId!));
                        }
                    }
                    if (!sameMembership.Contains(pair.Key) && !string.IsNullOrEmpty(pair.Value?.containerId))
                        changed.Add((pair.Key.ownership, pair.Value!.containerId!));
                    changed.Add(pair.Key);
                }
                foreach (var binding in plan.Bindings)
                {
                    var current = GetWritableStore(binding.Key.ownership).staticBindings;
                    if (current.TryGetValue(binding.Key.memberId, out string? prior) && prior is not null)
                        changed.Add((binding.Key.ownership, prior));
                    if (binding.Value.valueId is string next)
                        changed.Add((binding.Key.ownership, next));
                }
                HashSet<string>? retiredReplayRows = RetiredReplayRows(preparedExpansions);
                // Grid indexes go stale with the rows, and stay so until their
                // change publishes: a getter that read a grid is no hit
                // until then.
                BeginGridChange();
                gridChange = true;
                if (!isolatedPlacement)
                    NoteDepartures(plan);
                bool persisted = false;
                foreach (var pair in plan.Rows)
                {
                    if (isolatedPlacement && plan.PromotedRows is not null)
                    {
                        if (pair.Value is not null)
                            InstallTransferredRow(pair.Value);
                    }
                    else if (isolatedPlacement && plan.FreshPlacementVersion == plan.Version)
                    {
                        // Private placement rows have no old parent, binding or container.
                        // Publish every row through the ordinary change and save pipeline.
                        GetWritableStore(pair.Key.ownership).values.Add(pair.Key.id, pair.Value!);
                        IndexStoreWrite(pair.Key.ownership, pair.Value!, fresh: true);
                    }
                    else if (pair.Value is null)
                    {
                        GetWritableStore(pair.Key.ownership).values.Remove(pair.Key.id);
                        IndexStoreRemove(pair.Key.ownership, pair.Key.id);
                    }
                    else
                        StoreWritableValue(pair.Key.ownership, pair.Value);
                    persisted |= pair.Key.ownership == PersistedOwnership;
                }
                foreach (var pair in plan.Bindings)
                {
                    var bindings = GetWritableStore(pair.Key.ownership).staticBindings;
                    if (bindings.TryGetValue(pair.Key.memberId, out var previous) != pair.Value.present
                        || pair.Value.present && previous != pair.Value.valueId)
                        StaticBindingRevision++;
                    if (pair.Value.present)
                        bindings[pair.Key.memberId] = pair.Value.valueId;
                    else
                        bindings.Remove(pair.Key.memberId);
                    persisted |= pair.Key.ownership == PersistedOwnership;
                }
                if (persisted)
                    PersistedData.updatedAt = NeoTimestamp.Now();
                InstallConstructionBindings(plan);
                CommitListenerEntries(plan, preparedListeners);
                PersistedData.requiredSaveFormatRevision = NeoSaveFormat.Combine(PersistedData.requiredSaveFormatRevision, plan.RequiredSaveFormatRevision);
                plan.MarkInstalled();
                RefreshStaticInitializationPlans(plan);
                plan.LocalSelections?.Install();
                WriteRevision++;
                if (plan.HeldBy is null)
                    foreignWriteRevision = WriteRevision;
                BeginChangeBatch();
                batched = true;
                foreach (var row in listenerRows)
                    RecordListenerRow(row.scope, row.before, row.after,
                        row.after is not null && renamedOwners?.Contains((row.scope, row.after.id)) == true);
                // Effects the commit queues run once it publishes, inside its change batch.
                HoldGetterChanges();
                held = true;
                InstallCandidateExpansions(preparedExpansions, retiredReplayRows, changed);
                if (plan.HasExplicitPartitions)
                    RestampMovedExpansions(plan);
                if (plan.AdoptedPartitions is { } partitions)
                    StampAdoptedPartitions(partitions);
                if (plan.Bindings.Count != 0)
                {
                    InvalidateGetterMemo();
                    foreach (var binding in plan.Bindings)
                        InvalidateGetterMemoForRow(StaticReadKey(binding.Key.memberId, binding.Key.ownership));
                    NoteEffectBindingChange();
                }
                InvalidateGetterMemoForRows(changed, plan.HeldBy != null, plan, preparedExpansions);
                // Refresh implicit replay changes before any callbacks. Explicit
                // writes refresh through their ordinary publication below.
                if (sharedEvaluationContext is not null || NeoScript.NSGetterEvaluator.HasStoredEqualityIndexes(this))
                    foreach (var item in changed)
                        if (!plan.Rows.ContainsKey(item) || plan.IsSilent(item))
                            RefreshSharedEvaluationRow(item.ownership, item.valueId, plan);
                PublishPlan(changed, plan);
                if (plan.ListenerEntries is not null)
                    foreach (var change in plan.ListenerEntries)
                        if (change.Key.ownership == PersistedOwnership)
                            RaiseSaveListenerChanged(change.Key.rootId, change.Key.ownerId);
                EndGridChange();
                gridChange = false;
                using (SuspendContainerNotifications())
                {
                    foreach (var pair in plan.Rows)
                    {
                        var options = plan.Options(pair.Key);
                        if (options.Silent)
                        {
                            if (pair.Key.ownership == PersistedOwnership
                                && !suppressLiveAutoCommit && loader is NeoSaveSynchronizer synchronizer)
                                synchronizer.MarkDirtyValue(pair.Key.id, null);
                            continue;
                        }
                        // A detached move only changes membership at the root.
                        NotifyWritableValueChanged(pair.Key.ownership, pair.Key.id, options.ChangedField,
                            valueChanged: !(plan.UnchangedValueIds?.Contains(pair.Key.id) == true
                                && pair.Value is ObjectMemberValue { classId: not null, value: not null } parentRow
                                && WritesAnyChild(plan, pair.Key.ownership, parentRow)),
                            membershipChanged: isolatedPlacement ? pair.Key.id == plan.ObjectInsertion!.Value.instanceId
                                : !sameMembership.Contains(pair.Key), plan: plan);
                        if (!isolatedPlacement && oldContainers.TryGetValue(pair.Key, out string? containerId))
                            RaiseContainerChanged(pair.Key.ownership, containerId, plan);
                    }
                    if (preparedExpansions?.HiddenVirtualIds is { Count: > 0 } hidden)
                        foreach (var item in changed)
                            if (hidden.Contains(item.valueId) && !plan.Rows.ContainsKey(item))
                                DispatchWritableValueChange(item.ownership, item.valueId, plan);
                    if (plan.ConstructionBindings is not null)
                        foreach (var pair in plan.ConstructionBindings)
                            if (pair.Key.ownership == PersistedOwnership && !suppressLiveAutoCommit)
                                ScheduleLiveAutoCommit();
                    foreach (var pair in plan.Bindings)
                    {
                        OnStaticBindingChanged?.Invoke(pair.Key.ownership, pair.Key.memberId);
                        if (pair.Key.ownership == PersistedOwnership
                            && !suppressLiveAutoCommit && loader is NeoSaveSynchronizer synchronizer)
                            synchronizer.MarkDirtyStaticBinding(pair.Key.memberId);
                        if (pair.Key.ownership == PersistedOwnership && !suppressLiveAutoCommit)
                            ScheduleLiveAutoCommit();
                    }
                }
                plan.NotifyCompleted();
            }
            finally
            {
                if (pooledScratch)
                {
                    changed.Clear();
                    listenerRows.Clear();
                    oldContainers.Clear();
                    sameMembership.Clear();
                    commitScratchInUse = false;
                }
                if (gridChange)
                    EndGridChange();
                try
                {
                    if (held)
                        ReleaseGetterChanges();
                }
                finally
                {
                    if (batched)
                        EndChangeBatch();
                    plan.ReleaseParentCandidates();
                    if (--userFlushHolds == 0 && getterChangeHolds == 0)
                        FlushUserChanges();
                }
            }
            return true;
        }
    }
}

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
        internal void StageUnlinkedRemovals(
            NeoWritePlan plan, NeoValueOwnership ownership, IEnumerable<string> valueIds, Member? member)
        {
            IEnumerable<(string, Member?)> Roots()
            {
                foreach (var id in valueIds)
                    yield return (id, member);
            }
            StageUnlinkedRemovals(plan, ownership, Roots());
        }

        internal void StageUnlinkedRemovals(NeoWritePlan plan, NeoValueOwnership ownership,
            IEnumerable<(string valueId, Member? member)> roots,
            Action<IReadOnlyList<string>>? beforeRemovals = null)
        {
            // A detached default often has no writable rows at all. Find the
            // actual removals before walking global reachability, and share
            // that walk across all children released by one assignment.
            List<string> removals = RentIdList();
            HashSet<string> visited = RentIdSet();
            try
            {
                // A held batch can release rows it hasn't published.
                using (ReadCandidate(plan))
                    foreach (var root in roots)
                        StageOwnedRemoval(plan, ownership, root.valueId, root.member, false, visited, null, removals);
                RemoveUnreachable(plan, ownership, removals, beforeRemovals);
            }
            finally
            {
                ReturnIdList(removals);
                ReturnIdSet(visited);
            }
        }

        /// <summary>The one-row form above, which most removals are.</summary>
        /// <param name="beforeRemoval">Runs once before the first unreachable
        /// row is removed. Graphs retained by other roots do not invoke it.</param>
        internal void StageUnlinkedRemovals(
            NeoWritePlan plan, NeoValueOwnership ownership, string valueId, Member? member,
            Action? beforeRemoval = null)
        {
            List<string> removals = RentIdList();
            HashSet<string> visited = RentIdSet();
            try
            {
                StageOwnedRemoval(plan, ownership, valueId, member, false, visited, null, removals);
                RemoveUnreachable(plan, ownership, removals, beforeRemoval is null ? null : _ => beforeRemoval());
            }
            finally
            {
                ReturnIdList(removals);
                ReturnIdSet(visited);
            }
        }

        private void RemoveUnreachable(NeoWritePlan plan, NeoValueOwnership ownership, List<string> removals,
            Action<IReadOnlyList<string>>? beforeRemovals = null, (string id, Member? member)? replacement = null)
        {
            List<string>? held = sharedValueIds.Count != 0 ? new() : null;
            RemoveUnreachable(plan, ownership, removals, beforeRemovals, held, replacement);
            // The slot that let go may have typed the row differently from the
            // one that still holds it.
            if (held is { Count: > 0 })
                using (ReadCandidate(plan))
                    foreach (string id in held)
                        NeoTypeSources.PlaceHeld(this, plan, id);
        }

        private void RemoveUnreachable(NeoWritePlan plan, NeoValueOwnership ownership, List<string> removals,
            Action<IReadOnlyList<string>>? beforeRemovals, List<string>? held, (string id, Member? member)? replacement)
        {
            if (removals.Count == 0)
                return;
            HashSet<string> reachable;
            using (ReadCandidate(plan))
            {
                // A row a slot outside the removed graph shares stays.
                List<string>? returning = ownership == PersistedOwnership && sharedValueIds.Count != 0 ? new() : null;
                if (SharedRowsKept(ownership, removals, returning: returning, held: held) is { } kept)
                {
                    // The other slot keeps the row, so its locals stay bound to it.
                    if (held is not null && plan.HeldBy is { } batch)
                        foreach (string id in held)
                            batch.ForgetRelease(ownership, id);
                    if (returning is { Count: > 0 })
                        ReturnToUnplacedGraphs(plan, returning, kept);
                    removals.RemoveAll(kept.ContainsKey);
                    if (removals.Count == 0)
                        return;
                }
                bool unreachable = CanProveUnreachable(ownership, removals, replacement?.id);
                // What the replacement took from the row it replaces stays.
                // No committed row holds that slot yet when its collection is pending.
                if (!unreachable && replacement is { } next)
                {
                    var taken = new HashSet<string>();
                    MarkReachableValue(ownership, next.id, taken, next.member);
                    if (removals.RemoveAll(taken.Contains) != 0)
                    {
                        if (removals.Count == 0)
                            return;
                        unreachable = CanProveUnreachable(ownership, removals);
                    }
                }
                if (unreachable)
                {
                    beforeRemovals?.Invoke(removals);
                    foreach (string id in removals)
                        RemoveOwnedRow(plan, ownership, id);
                    return;
                }
                reachable = BuildReachableWritableValueIds(ownership);
            }
            removals.RemoveAll(reachable.Contains);
            if (removals.Count == 0)
                return;
            beforeRemovals?.Invoke(removals);
            foreach (string id in removals)
                RemoveOwnedRow(plan, ownership, id);
        }

        /// <summary>
        /// Stages <paramref name="next"/> over the row at its own id. An
        /// in-place replacement keeps the slot id, so nothing else frees what
        /// the replaced row owned. It releases the owned children that
        /// <paramref name="next"/> no longer links, plus the replaced
        /// instance's sparse footprint.
        /// </summary>
        internal void StageInPlaceReplacement(
            NeoWritePlan plan, NeoValueOwnership ownership, MemberValue next, Member? member,
            string? changedField = null, Action<IReadOnlyList<string>>? beforeRemovals = null)
        {
            // A pending collection's row is the one replaced, and preparing
            // the batch must not restage it over the replacement.
            MemberValue? previous = plan.HeldBy?.PendingRow(ownership, next.id) ?? plan.Resolve(ownership, next.id);
            // The replacement keeps the slot's lineage, which its derived id
            // follows. Implicit listeners capture their initializer's owner.
            next.sourceValueId ??= previous?.sourceValueId;
            // The replacement keeps the slot, so it reads its children from
            // the slot's placement until the caller places it again (P127 §12.1).
            if (previous is not null && next.genericBindings is null && next.typeSource is null)
            {
                next.genericBindings = previous.genericBindings;
                next.typeSource = previous.typeSource;
            }
            // A released child's type can read from the row being replaced, so
            // the walk that finds what it owned runs before the replacement
            // hides that row.
            List<string>? removals = previous is null ? null : ReleasedRows(plan, ownership, previous, next, member);
            plan.HeldBy?.Discard(ownership, next.id);
            if (removals is null && IsPlainLeaf(next, member))
                plan.SetLeaf(ownership, next, changedField, NeoWritePlan.LeafStage.Replacement);
            else
                plan.Set(ownership, next, changedField);
            plan.RecordReplacement(ownership, next.id);
            StageVirtualFootprintRemoval(plan, ownership, next.id);
            if (removals is null)
                return;
            try
            {
                RemoveUnreachable(plan, ownership, removals, beforeRemovals, (next.id, member));
            }
            finally
            {
                ReturnIdList(removals);
            }
        }

        /// <summary>
        /// The rows <paramref name="previous"/> owns that <paramref name="next"/>
        /// no longer links, or null when there are none. Rented; the caller returns it.
        /// </summary>
        private List<string>? ReleasedRows(
            NeoWritePlan plan, NeoValueOwnership ownership, MemberValue previous, MemberValue next, Member? member)
        {
            List<(string valueId, Member? member)>? released = null;
            foreach (var child in EnumerateOwnedChildLinks(previous, member))
                if (ChildOwnership(child.member, ownership) == ownership)
                    (released ??= new()).Add(child);
            if (released is null)
                return null;
            var kept = new HashSet<string>();
            foreach (var child in EnumerateOwnedChildLinks(next, member))
                kept.Add(child.valueId);
            released.RemoveAll(child => kept.Contains(child.valueId));
            if (released.Count == 0)
                return null;
            List<string> removals = RentIdList();
            HashSet<string> visited = RentIdSet();
            try
            {
                foreach (var child in released)
                    StageOwnedRemoval(plan, ownership, child.valueId, child.member, false, visited, null, removals);
            }
            finally
            {
                ReturnIdSet(visited);
            }
            if (removals.Count != 0)
                return removals;
            ReturnIdList(removals);
            return null;
        }

        /// <summary>
        /// Drops from <paramref name="rows"/> what <paramref name="holder"/>,
        /// not yet staged, owns.
        /// </summary>
        internal void ExceptOwned(NeoWritePlan plan, NeoValueOwnership ownership, MemberValue holder, Member member,
            Dictionary<(NeoValueOwnership scope, string id), string> rows)
        {
            HashSet<string>? visited = null;
            var owned = new List<string>();
            foreach (var child in EnumerateOwnedChildLinks(holder, member))
                if (rows.ContainsKey((ownership, child.valueId)))
                    StageOwnedRemoval(plan, ownership, child.valueId, child.member, false, visited ??= new(), null, owned);
            foreach (string id in owned)
                rows.Remove((ownership, id));
        }

        /// <param name="beforeRemovals">Sees the rows removed outright before they go.</param>
        internal void StageOwnedRemoval(
            NeoWritePlan plan, NeoValueOwnership ownership, string valueId, Member? member,
            bool tombstone = false, Action<IReadOnlyList<string>>? beforeRemovals = null)
        {
            HashSet<string> visited = RentIdSet();
            List<string>? removals = beforeRemovals is null ? null : RentIdList();
            try
            {
                StageOwnedRemoval(plan, ownership, valueId, member, tombstone, visited, null, removals);
                if (removals is { Count: > 0 })
                {
                    beforeRemovals!(removals);
                    foreach (string id in removals)
                        RemoveOwnedRow(plan, ownership, id);
                }
            }
            finally
            {
                if (removals is not null)
                    ReturnIdList(removals);
                ReturnIdSet(visited);
            }
        }

        private void StageOwnedRemoval(
            NeoWritePlan plan, NeoValueOwnership ownership, string valueId, Member? member,
            bool tombstone, HashSet<string> visited, HashSet<string>? reachable, List<string>? removals = null,
            MemberValue? resolved = null, bool exclusive = false)
        {
            if (reachable?.Contains(valueId) == true || !visited.Add(valueId))
                return;
            MemberValue? stored = null;
            bool writable = !tombstone && plan.TryGetWritable(ownership, valueId, out stored);
            var retiring = plan.ReclaimingEntries && writable && plan.HeldBy == null && ReadsUnobserved
                && candidateReplay == null && candidateReadPlan == null && stored!.IsRemoved == false;
            MemberValue? row = resolved ?? (retiring ? stored : plan.HeldBy?.PendingRow(ownership, valueId) ?? plan.Resolve(ownership, valueId));
            // A recipe replays from the rows its constructor arguments name, so
            // such a row outlives its owner. It leaves its container and keeps
            // what it owns; reachability reclaims it once no recipe names it.
            // Staged removals check too: their reachability walk cannot keep an
            // input whose stored recipe is itself unreachable, and that recipe
            // still replays on load.
            if (writable && !exclusive && IsLiveConstructorInput(plan, ownership, valueId, visited))
            {
                if (stored!.containerId is not null)
                {
                    MemberValue unlinked = CloneRowForWrite(stored);
                    unlinked.containerId = null;
                    plan.Set(ownership, unlinked);
                }
                return;
            }
            if (tombstone && row is not null && IsAuthoredArgument(valueId))
            {
                MemberValue unlinked = CloneRowForWrite(row);
                unlinked.containerId = MemberValue.NoContainer;
                plan.Set(ownership, unlinked);
                return;
            }
            if (writable && plan.ReclaimingEntries && ReferenceEquals(row, stored) && IsStoredLeaf(row))
            {
                RemoveOwnedRow(plan, ownership, valueId);
                return;
            }
            List<(string valueId, Member? member)>? sessionChildren = null;
            int removalsBefore = removals?.Count ?? 0;
            if (row is not null)
            {
                // An unread private field has no row to release. Alias transfers
                // and plans held across calls still need the complete graph.
                bool storedOnly = (plan.RemovingLayerEntries || plan.ReclaimingEntries)
                    && writable && removals == null && reachable == null && plan.HeldBy == null
                    && ownership == NeoValueOwnership.Save && ReferenceEquals(stored, row);
                foreach (var child in new OwnedChildLinks(this, row, member, storedOnly))
                {
                    NeoValueOwnership childOwnership = ChildOwnership(child.member, ownership);
                    if (childOwnership != ownership)
                    {
                        // A placed Save object can own transient fields. Collect only
                        // on definite removal, after ruling out a retained recipe.
                        if (ownership == NeoValueOwnership.Save && childOwnership == NeoValueOwnership.Session
                            && removals is null && reachable is null && (writable || tombstone)
                            && plan.TryGetWritable(childOwnership, child.valueId, out _))
                            (sessionChildren ??= new()).Add((child.valueId, child.member));
                        continue;
                    }
                    StageOwnedRemoval(plan, ownership, child.valueId, child.member, false, visited, reachable, removals);
                }
                if (member is ListMember list && IsUnorderedList(list))
                {
                    Member? entry = TryResolveCollectionEntryMember(member, row);
                    var entries = new HashSet<string>(EnumerateContainerMemberValueIds(ownership, valueId));
                    entries.UnionWith(plan.ContainerCandidates(valueId));
                    foreach (string childId in entries)
                        StageOwnedRemoval(plan, ownership, childId, entry, false, visited, reachable, removals);
                }
            }
            if (tombstone)
            {
                plan.HeldBy?.Discard(ownership, valueId);
                NeoTimestamp now = NeoTimestamp.Now();
                plan.Set(ownership, new NullMemberValue
                {
                    id = valueId,
                    createdAt = now,
                    updatedAt = now,
                    mark = NeoValueMarks.Removed,
                }, "mark");
                StageVirtualFootprintRemoval(plan, ownership, valueId);
            }
            // A pending collection is writable once the held batch commits.
            else if (writable || plan.HeldBy?.Collection(ownership, valueId) is not null)
            {
                if (removals is not null)
                    removals.Add(valueId);
                else
                    RemoveOwnedRow(plan, ownership, valueId);
            }
            // A script can still hold a default that stores no row of its own.
            // It is released with the stored rows it owns, so the held value
            // keeps both. An unwritten default owns none.
            else if (removals is not null && removals.Count > removalsBefore && row is ObjectMemberValue
                && ActiveScriptContext is { } script
                && NeoScript.NSGetterEvaluator.HasClassAliases(script, ownership, valueId))
                removals.Add(valueId);
            if (sessionChildren is not null)
                StageUnlinkedRemovals(plan, NeoValueOwnership.Session, sessionChildren);
        }

        private static bool IsStoredLeaf(MemberValue? row) =>
            row is { IsRemoved: false, containerId: null, comparer: null, typeSource: null, valueType: null }
               and (NumberMemberValue or BoolMemberValue or StringMemberValue or Vector2MemberValue or Vector3MemberValue);

        private void RemoveOwnedRow(NeoWritePlan plan, NeoValueOwnership ownership, string valueId)
        {
            plan.HeldBy?.Discard(ownership, valueId);
            plan.Remove(ownership, valueId);
            StageVirtualFootprintRemoval(plan, ownership, valueId);
        }

        /// <summary>
        /// P75: a virtual root's stored overrides (materialized spines, pins)
        /// live at ids minted from that root's namespace, so nothing else owns
        /// them and they die with it, along with what they own. Reachability
        /// cannot prove this before the write installs: the root's committed
        /// expansion still links them. A removal stays in its own store, plus
        /// the Session overlay above a removed Save root; a Session tombstone
        /// over a Save root leaves the Save overrides for when it lifts.
        /// </summary>
        private void StageVirtualFootprintRemoval(NeoWritePlan plan, NeoValueOwnership ownership, string rootId)
        {
            if (!virtualFootprintByRoot.TryGetValue(rootId, out var footprint))
                return;
            // Reclamation stages removals only. A virtual default without a
            // stored override has no row to remove from either writable store.
            bool retiring = plan.ReclaimingEntries && ReadsUnobserved;
            if (retiring && footprintPins.TryGetValue(rootId, out var pins))
                footprint = pins;
            foreach (string id in footprint)
            {
                if (id == rootId)
                    continue;
                if (retiring && candidateReplay == null && candidateReadPlan == null && ExistingValueNode(id) is { } stored)
                {
                    if (stored.save == null && stored.session == null)
                        continue;
                    if (ownership == NeoValueOwnership.Save && stored.session == null && IsStoredLeaf(stored.save))
                    {
                        StageOwnedRemoval(plan, ownership, id, null);
                        continue;
                    }
                }
                bool observed = false;
                Drop(ownership, id, ref observed);
                if (ownership != NeoValueOwnership.Session)
                    Drop(NeoValueOwnership.Session, id, ref observed);
            }

            // Independently replayed children have their own footprints. A
            // sparse parent has no stored edge to those partitions, but its
            // removal must still release their materialized pins.
            if (nestedReplayRootsByOwner.TryGetValue(rootId, out var nestedRoots))
                foreach (string childId in nestedRoots)
                {
                    Member? member = TryInferMemberForValueId(childId, out var declaration) ? declaration : null;
                    StageOwnedRemoval(plan, ownership, childId, member);
                    if (ownership != NeoValueOwnership.Session)
                        StageOwnedRemoval(plan, NeoValueOwnership.Session, childId, member);
                }

            void Drop(NeoValueOwnership store, string id, ref bool observed)
            {
                if (!plan.TryGetWritable(store, id, ref observed, out var current))
                    return;
                if (retiring && IsStoredLeaf(current))
                    StageOwnedRemoval(plan, store, id, null);
                else
                    StageOwnedRemoval(plan, store, id, TryInferMemberForValueId(id, out Member? member) ? member : null);
            }
        }
    }
}
