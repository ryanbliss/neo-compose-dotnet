// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using InvalidOperationException = System.InvalidOperationException;

namespace NeoCompose.Runtime
{
    /// <summary>
    /// NeoClient owns a live save file instance.
    /// </summary>
    public partial class NeoClient : INeoClient
    {
        private static readonly HashSet<NeoClient> activeClients = new();
        public NeoScript.NeoRandom Random
        {
            get;
        }

        public delegate string BuildSaveName();
        /// <param name="args">
        /// The prepared arguments, valid only until the invoker returns: a
        /// NeoScript call site reuses the array for its next call.
        /// </param>
        /// <param name="typeArguments">A generic Function's type arguments, by position; null otherwise (P110 §5).</param>
        public delegate object? NeoNativeFunctionInvoker(
            NeoClient client,
            object? receiver,
            object?[] args,
            Json.TypeInfo[]? typeArguments);
        public delegate void NeoDeferredNativeFunctionInvoker(
            NeoClient client,
            object? receiver,
            object?[] args,
            Json.TypeInfo[]? typeArguments,
            NeoDeferredFunctionBase deferred);
        public NeoMemberClass assets
        {
            get; protected set;
        }
        public NeoMemberClassWritable save
        {
            get; protected set;
        }
        public NeoMemberClassWritable session
        {
            get; protected set;
        }
        /// <summary>
        /// The User root (P104 §4.3). A save client reads it through its user
        /// client and never writes it.
        /// </summary>
        public NeoMemberClassWritable user
        {
            get; protected set;
        }
        public NeoMemberClass AssetsRoot => assets;
        public NeoMemberClassWritable SaveRoot => save;
        public NeoMemberClassWritable SessionRoot => session;
        public NeoLocalization Localization
        {
            get;
        }

        /// <summary>
        /// The active-save abstraction this client persists through (normally a
        /// <see cref="NeoSaveSynchronizer"/>). Exposed so callers can reach the
        /// synchronizer's lifecycle events and active-save state.
        /// </summary>
        public INeoSaveLoader Synchronizer => loader;

        /// <summary>
        /// The cloud save transport, or null when the active loader is local-only or
        /// a custom <see cref="INeoSaveLoader"/> without one.
        /// </summary>
        public INeoApiClient? ApiClient => (loader as NeoSaveSynchronizer)?.ApiClient;

        /// <summary>
        /// The runtime authentication backing cloud sync, or null when local-only or a
        /// custom loader without one.
        /// </summary>
        public NeoAuthentication? Authentication => (loader as NeoSaveSynchronizer)?.Authentication;

        /// <summary>
        /// Flat registry of every constructed <see cref="NeoMember"/>,
        /// keyed by <see cref="NeoNodeKey"/>. Each
        /// <see cref="NeoMember"/> registers itself at the end of
        /// construction so consumers (and the
        /// <see cref="NeoMember.Create"/> /
        /// <see cref="NeoMember.CreateWritable"/> factories) can look up
        /// existing instances and reuse them rather than constructing
        /// duplicates that share the same wire identity.
        /// </summary>
        internal IReadOnlyDictionary<NeoNodeKey, NeoMember> nodes => nodesInternal;
        private readonly Dictionary<NeoNodeKey, NeoMember> nodesInternal = new();
        private readonly Dictionary<NeoNodeKey, NeoGeneratedClassValue> generatedValuesInternal = new();
        // Row id -> live public wrappers, so reclaiming rows never scans the
        // registry. One wrapper, or a set when several views share the row.
        private readonly Dictionary<string, object> generatedValuesByValueId = new();
        private readonly Dictionary<string, object> animationClips = new();
        /// <summary>
        /// P67 §7.2 — one <c>NeoVariant&lt;T&gt;</c> handle per (variant id or
        /// base class id, T). Typed <c>object</c> for the same reason
        /// <see cref="animationClips"/> is: the handle is an open generic, so
        /// the type check happens on retrieval.
        /// </summary>
        private readonly Dictionary<string, object> variantHandles = new();
        private Dictionary<string, (VariantRecord record, ClassMember? member)>? variantsByValueId;

        private Dictionary<string, (VariantRecord record, ClassMember? member)> VariantGraphs => variantsByValueId ??= IndexVariants();

        private Dictionary<string, (VariantRecord record, ClassMember? member)> IndexVariants()
        {
            var result = new Dictionary<string, (VariantRecord record, ClassMember? member)>(System.StringComparer.Ordinal);
            foreach (var record in data.variants.Values)
                if (!string.IsNullOrEmpty(record.valueId))
                    result.TryAdd(record.valueId, (record, null));
            return result;
        }

        // The declaration belongs to this export. Recompile clears the index.
        // A replay can substitute a different row, so cache only the asset.
        internal ClassMember VariantGraphMember(VariantRecord record, ObjectMemberValue row)
        {
            if (!data.values.TryGetValue(record.valueId, out var asset) || !ReferenceEquals(row, asset)
                || !VariantGraphs.TryGetValue(record.valueId, out var graph) || !ReferenceEquals(graph.record, record))
                return NeoVariantSupport.GraphMember(this, record, row);
            if (graph.member is { } existing && existing.DeclaredClassId == row.classId
                && existing.createdAt.Equals(row.createdAt) && existing.updatedAt.Equals(row.updatedAt))
                return existing;
            var member = NeoVariantSupport.GraphMember(this, record, row);
            VariantGraphs[record.valueId] = (record, member);
            return member;
        }

        /// <summary>
        /// P127 §4.9. The type a variant's <c>TObject</c> binds to: its
        /// owning class, closed by the record's <c>typeArguments</c>
        /// (<c>Box&lt;int&gt;</c>). The record is the one source of the
        /// target; a variant graph's root row carries no stamp for it.
        /// </summary>
        internal static TypeBinding VariantTarget(VariantRecord record) =>
            TypeBinding.Closed(new TypeHead(MemberKind.Class, false, classId: record.classId), record.typeArguments);

        /// <summary>
        /// Compiled definitions, keyed exactly as <see cref="animationClips"/>
        /// is. Kept apart from the handle dictionary because that one is typed
        /// <c>object</c> over an open generic; this one is what
        /// <see cref="System.IDisposable"/> has to reach.
        /// </summary>
        private readonly Dictionary<string, NeoAnimationDefinition> animationDefinitions =
            new();
        private readonly HashSet<string> reportedAnimationChildSkips =
            new(System.StringComparer.Ordinal);
        private readonly HashSet<string> reportedAnimationApplySkips =
            new(System.StringComparer.Ordinal);
        private readonly NeoAnimationCoordinator animationCoordinator = new();
        // Constructed once per turn. Usually one entry, with standalone
        // dialogues in tests sometimes active alongside it.
        private readonly List<NeoDialogue> activeDialogues = new();
        private readonly HashSet<NeoDeferredFunctionBase> activeDirectDeferredFunctions = new();
        private readonly object activeDirectDeferredFunctionsLock = new();
        private readonly Dictionary<string, NeoResolvedNSFunction> resolvedNSFunctions = new();
        /// <summary>#2487. Each callable row's signature, so chains fold once per schema.</summary>
        private readonly Dictionary<string, NeoChainSignature?> callableSignatures =
            new(System.StringComparer.Ordinal);
        private readonly object resolvedNSFunctionsLock = new();
        private readonly Dictionary<string, NeoClassNode> classNodes = new(System.StringComparer.Ordinal);
        private NeoInterfaceImplementers? interfaceImplementers;

        /// <summary>The P113 §3.5 implementer index for the current schema.</summary>
        internal NeoInterfaceImplementers InterfaceImplementers =>
            interfaceImplementers ??= new NeoInterfaceImplementers(this, data);
        // The client indexes all information about an id together. Most
        // virtual fields have a live node. Removing a private field retires
        // both in one lookup. An explicit pin can still have a placement
        // after the default itself is gone.
        internal struct RowSlot
        {
            internal NeoValueNode? node;
            internal bool indexed;
            internal bool observed;
            internal bool noScriptViews;
            internal MemberValue? row;
            internal NeoValueOwnership owner;
            private VirtualAddress? address;
            private NeoValueOwnership childStore, parentStore;
            private string? ownerRoot;
            internal bool placedAtRoot;
            internal string? root
            {
                get => ownerRoot;
                set
                {
                    ownerRoot = value;
                    placedAtRoot = address != null && address.rootId == value;
                }
            }

            internal VirtualClassPlacement? placement
            {
                get => address != null ? new VirtualClassPlacement(address, childStore, parentStore) : null;
                set
                {
                    var next = value.GetValueOrDefault();
                    address = next.address;
                    placedAtRoot = address != null && address.rootId == ownerRoot;
                    childStore = next.ownership;
                    parentStore = next.parentOwnership;
                }
            }
            internal bool TryPlacement(out VirtualClassPlacement value)
            {
                value = new VirtualClassPlacement(address!, childStore, parentStore);
                return address != null;
            }
            internal bool Linked => address != null;
            internal string? PlacementRoot => address?.rootId;
        }

        private Dictionary<string, RowSlot> rowIndex = new(System.StringComparer.Ordinal);

        private bool TryVirtualValue(string id, out (MemberValue row, NeoValueOwnership owner) value)
        {
            rowIndex.TryGetValue(id, out var slot);
            value = (slot.row!, slot.owner);
            return slot.row != null;
        }

        internal bool TryCommittedPlacement(string id, out VirtualClassPlacement placement)
        {
            rowIndex.TryGetValue(id, out var slot);
            return slot.TryPlacement(out placement);
        }

        private bool TryFootprintRoot(string id, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? root)
        {
            rowIndex.TryGetValue(id, out var slot);
            root = slot.root;
            return root != null;
        }

        // Lazy reads can create nodes during enumeration. Walk placement
        // membership, which changes only when a replay publishes.
        private IEnumerable<string> PlacedVirtualIds()
        {
            foreach (var group in virtualClassChildIdsByRoot)
                foreach (string id in group.Value)
                    if (rowIndex.TryGetValue(id, out var slot) && slot.PlacementRoot == group.Key)
                        yield return id;
        }

        private void MarkViews(string id)
        {
            if (rowIndex.TryGetValue(id, out var slot) && slot.row != null && !slot.indexed)
            {
                slot.indexed = true;
                rowIndex[id] = slot;
                if (slot.root != null && id != slot.root && footprintPins.TryGetValue(slot.root, out var pins))
                    pins.Add(id);
            }
        }

        // Installed defaults evict the previous view. Most children stay
        // unread for their entire lifetime, so retire only views created since.
        internal void MarkScriptViews(string id)
        {
            if (rowIndex.TryGetValue(id, out var slot) && slot.noScriptViews)
            {
                slot.noScriptViews = false;
                rowIndex[id] = slot;
            }
        }

        private void SetVirtualValue(string id, MemberValue row, NeoValueOwnership owner, bool noScriptViews = false)
        {
            rowIndex.TryGetValue(id, out var slot);
            if (slot.row == null)
            {
                slot.indexed = nodesByValueId.ContainsKey(id) || generatedValuesByValueId.ContainsKey(id);
                slot.observed = getterMemoEntriesByRow.ContainsKey(id);
            }
            slot.noScriptViews = noScriptViews;
            slot.row = row;
            slot.owner = owner;
            rowIndex[id] = slot;
        }

        private void PutRowSlot(string id, RowSlot slot)
        {
            if (slot.node != null || slot.row != null || slot.Linked || slot.root != null)
                rowIndex[id] = slot;
            else
                rowIndex.Remove(id);
        }


        private bool VirtualRow(string id, out MemberValue row)
        {
            bool found = TryVirtualValue(id, out var entry);
            row = entry.row;
            return found;
        }

        private bool VirtualOwner(string id, out NeoValueOwnership store)
        {
            bool found = TryVirtualValue(id, out var entry);
            store = entry.owner;
            return found;
        }
        private readonly Dictionary<string, Dictionary<string, string>> virtualClassChildren = new();
        private readonly Dictionary<string, HashSet<string>> virtualEntriesByContainer = new();
        private readonly Dictionary<string, string> virtualContainerByRow = new();
        private readonly Dictionary<string, HashSet<string>> virtualValueIdsByRoot = new();
        private readonly Dictionary<string, Dictionary<string, NeoValueOwnership>> virtualClassParentIdsByRoot = new();
        private readonly Dictionary<string, HashSet<string>> virtualClassChildIdsByRoot = new();
        private bool isDisposed;

        internal bool TryGetResolvedNSFunction(
            string memberId,
            [NotNullWhen(true)] out NeoResolvedNSFunction? function)
        {
            lock (resolvedNSFunctionsLock)
            {
                return resolvedNSFunctions.TryGetValue(memberId, out function);
            }
        }

        internal bool TryGetCallableSignature(
            string memberId,
            out NeoChainSignature? signature)
        {
            lock (resolvedNSFunctionsLock)
            {
                return callableSignatures.TryGetValue(memberId, out signature);
            }
        }

        internal void CacheCallableSignature(
            string memberId,
            NeoChainSignature? signature)
        {
            lock (resolvedNSFunctionsLock)
            {
                callableSignatures[memberId] = signature;
            }
        }

        internal NeoResolvedNSFunction CacheResolvedNSFunction(
            NeoResolvedNSFunction function)
        {
            lock (resolvedNSFunctionsLock)
            {
                if (resolvedNSFunctions.TryGetValue(
                        function.MemberId,
                        out var existing))
                {
                    return existing;
                }
                resolvedNSFunctions[function.MemberId] = function;
                return function;
            }
        }

        /// <summary>
        /// Read-only views over the underlying project + save maps.
        /// Exposed for evaluators / inspectors that need to enumerate
        /// the full set rather than fetch one-at-a-time via
        /// <see cref="TryGetMember{T}"/> et al. The returned
        /// dictionaries are the same instances the client reads from
        /// internally — mutations through these views propagate.
        /// </summary>
        internal IReadOnlyDictionary<string, Member> members => data.members;
        internal IReadOnlyDictionary<string, MemberValue> values => data.values;
        internal IReadOnlyDictionary<string, NeoSchemaClass> classes => data.classes;
        internal IReadOnlyDictionary<string, ConstructorRecord> constructors =>
            data.constructors;
        internal IReadOnlyDictionary<string, VariantRecord> variants =>
            data.variants;
        internal IReadOnlyDictionary<string, VariantFolderRecord> variantFolders =>
            data.variantFolders;
        internal IReadOnlyDictionary<string, Interface> interfaces => data.interfaces;
        internal IReadOnlyDictionary<string, Enum> enums => data.enums;
        internal IReadOnlyDictionary<string, Dialogue> dialogues => data.dialogues;
        internal IReadOnlyDictionary<string, DialogueGroup> dialogueGroups => data.dialogueGroups;

        /// <summary>
        /// The dialogues API (the generated <c>NeoDialogues</c>), registered by
        /// <see cref="NeoDialoguesBase"/> at construction. Lets runtime values
        /// such as <see cref="NeoDialogueReference"/> trigger dialogues without a
        /// compile-time dependency on the generated client.
        /// </summary>
        internal NeoDialoguesBase? DialoguesApi
        {
            get; private set;
        }

        internal void RegisterDialoguesApi(NeoDialoguesBase api)
        {
            DialoguesApi = api;
        }
        internal IReadOnlyDictionary<string, PriorityGroup> priorityGroups => data.priorityGroups;
        internal IReadOnlyDictionary<string, MemberValue> saveValues => saveData.values;
        internal IReadOnlyDictionary<string, MemberValue> persistedValues => PersistedData.values;
        internal IReadOnlyDictionary<string, MemberValue> sessionValues => candidateReplay?.SessionRows ?? sessionData.values;
        internal Project project => data.project;
        internal ProjectData ProjectDataForRuntime => data;
        internal bool IsDisposed => isDisposed;
        internal int ActiveDialogueCount => activeDialogues.Count;
        internal NeoAnimationCoordinator AnimationCoordinator => animationCoordinator;

        /// <summary>
        /// P67 §7.2 — the cached handle for one declared variant. Cached like a
        /// clip is, and for the same reason: a `Variants` entry is a property,
        /// so a loop that reads it every frame must not mint a handle per read.
        /// </summary>
        internal NeoVariant<T> GetOrCreateVariant<T>(string variantId)
            where T : NeoGeneratedClassValue
        {
            EnsureNotDisposed();
            if (!TryGetVariant(variantId, out VariantRecord? record))
            {
                throw new InvalidOperationException(
                    $"Variant '{variantId}' is not in this project export. Run `neo pull` and `neo export`.");
            }
            return GetOrCreateVariantHandle<T>(
                $"variant\u001f{variantId}",
                record.classId,
                record);
        }

        /// <summary>
        /// P67 §3.4 — the cached handle for a class's reserved `Base` entry.
        /// Keyed by class id in the same map: a base entry and a declared
        /// variant can never collide, because a record id and a class id are
        /// distinguished by the key prefix - and the requesting `T` is part of
        /// the key too (see <see cref="GetOrCreateVariantHandle"/>).
        /// </summary>
        internal NeoVariant<T> GetOrCreateBaseVariant<T>(string classId)
            where T : NeoGeneratedClassValue
        {
            EnsureNotDisposed();
            return GetOrCreateVariantHandle<T>(
                $"base\u001f{classId}",
                classId,
                record: null);
        }

        /// <summary>P68 §7 — cached generated-tree handle for a lookup variant.</summary>
        internal NeoLookupVariant<T, TValue> GetOrCreateLookupVariant<T, TValue>(
            string variantId)
            where T : NeoGeneratedClassValue
            where TValue : NeoGeneratedClassValue
        {
            EnsureNotDisposed();
            if (!TryGetVariant(variantId, out VariantRecord? record))
            {
                throw new InvalidOperationException(
                    $"Variant '{variantId}' is not in this project export. Run `neo pull` and `neo export`.");
            }
            string key = $"lookup\u001f{variantId}\u001f{typeof(T).FullName}\u001f{typeof(TValue).FullName}";
            if (variantHandles.TryGetValue(key, out var existing))
            {
                if (existing is NeoLookupVariant<T, TValue> match)
                    return match;
                throw new InvalidOperationException(
                    $"Lookup variant cache key '{key}' changed target type; regenerate the project's C# types.");
            }
            var handle = new NeoLookupVariant<T, TValue>(this, record);
            variantHandles.Add(key, handle);
            return handle;
        }

        private NeoVariant<T> GetOrCreateVariantHandle<T>(
            string cacheKey,
            string classId,
            VariantRecord? record)
            where T : NeoGeneratedClassValue
        {
            // P67 6 covariance is DATA-level: the stored classId may be a
            // subclass of a member's declared target, so one record is
            // legitimately resolved under more than one `T` in the same client
            // - as `NeoVariant<Base>` through a base-typed member read, and as
            // `NeoVariant<Sub>` through the subclass's own Variants tree.
            // `NeoVariant<T>` stays sealed and invariant, so the handle is
            // per-(record, T) and the key has to be too; keying by record
            // alone made whichever surface asked second throw.
            string typedKey = $"{cacheKey}{typeof(T).FullName}";
            if (variantHandles.TryGetValue(typedKey, out var existing))
            {
                if (existing is NeoVariant<T> match)
                    return match;
                throw new InvalidOperationException(
                    $"Variant cache key '{typedKey}' changed target type; regenerate the project's C# types.");
            }
            var handle = new NeoVariant<T>(this, classId, record);
            variantHandles.Add(typedKey, handle);
            return handle;
        }

        /// <summary>
        /// Generated-code support for resolving the per-instance cached
        /// animation handle for one clip schema key. Application code should
        /// normally use the generated clip property instead.
        /// </summary>
        [System.ComponentModel.EditorBrowsable(
            System.ComponentModel.EditorBrowsableState.Never)]
        public NeoAnimationClip<T> GetOrCreateAnimationClip<T>(
            T target,
            string schemaKey)
            where T : NeoGeneratedClassValue
        {
            EnsureNotDisposed();
            string cacheKey = $"{target.AnimationInstanceIdentity}\u001f{schemaKey}";
            if (animationClips.TryGetValue(cacheKey, out var existing))
            {
                if (existing is NeoAnimationClip<T> match)
                    return match;
                throw new InvalidOperationException(
                    $"Animation clip cache key '{schemaKey}' changed target type; regenerate the project's C# types.");
            }
            NeoAnimationDefinition definition = NeoAnimationCompiler.Compile(target, schemaKey);
            var clip = new NeoAnimationClip<T>(
                target,
                target.AnimationInstanceIdentity,
                definition.FPS,
                definition.Duration,
                animationCoordinator,
                definition.PreparePlayback,
                null, definition);
            animationClips.Add(cacheKey, clip);
            // The definition is what P48 §3.1's segment sources hang off, and
            // they hold OnWritableValueChanged handlers. The handle has no
            // reference to it — only its two delegates — so the cache keeps the
            // definition beside the handle and disposes the two together.
            animationDefinitions.Add(cacheKey, definition);
            return clip;
        }

        /// <summary>
        /// Whether a skipped animation child reference has not been reported
        /// yet, claiming it if so. The spec's granularity is one log per
        /// (clip, reference) — not per instance, and not once more per parent
        /// for a shared child clip, whose nested compile bypasses the clip
        /// cache entirely — so fifty placements missing the same optional slot
        /// produce one warning between them.
        /// <para>
        /// Cleared by <see cref="InvalidateAnimationClips"/>, which drops every
        /// compiled clip, so a genuine re-compile of the whole project reports
        /// again. Deliberately <b>not</b> cleared by
        /// <see cref="ReleaseAnimationClips"/>: that drops one value's clips,
        /// and this key is not value-scoped — resetting it there would let a
        /// single despawn mid-spawn-wave restore exactly the per-instance
        /// warning storm the dedup exists to stop, while telling an author
        /// nothing new about an unchanged authored graph.
        /// </para>
        /// </summary>
        internal bool ShouldReportAnimationChildSkip(
            string clipKey,
            string sourceChildId)
        {
            return reportedAnimationChildSkips.Add(
                $"{clipKey}\u001f{sourceChildId}");
        }

        /// <summary>
        /// Whether an APPLY-time animation skip has not been reported yet,
        /// claiming it if so. P42 §1.4's grain is one warning per (clip, frame,
        /// member); <paramref name="skipKey"/> is that triple, pre-built lazily
        /// by the compiled write so a clip looping at 8 FPS allocates nothing
        /// per tick on the overwhelmingly common non-skipping path.
        /// <para>
        /// A separate set from <see cref="ShouldReportAnimationChildSkip"/>:
        /// that one is compile-time and keyed by (clip, child reference), and
        /// conflating the two would let one silence the other. Cleared on the
        /// same schedule — <see cref="InvalidateAnimationClips"/> and dispose —
        /// and deliberately NOT by <see cref="ReleaseAnimationClips"/>, for the
        /// same reason plus one more: a looping clip re-enters the same frame
        /// forever, so an apply-time set faces strictly more pressure than the
        /// compile-time one.
        /// </para>
        /// </summary>
        internal bool ShouldReportAnimationApplySkip(string skipKey)
        {
            return reportedAnimationApplySkips.Add(skipKey);
        }

        internal void ReleaseAnimationClips(NeoGeneratedClassValue target)
        {
            if (animationClips.Count == 0)
                return;
            string prefix = $"{target.AnimationInstanceIdentity}\u001f";
            var remove = new List<string>();
            var players = new List<INeoAnimationPlayer>();
            foreach (var pair in new List<KeyValuePair<string, object>>(animationClips))
            {
                if (!pair.Key.StartsWith(prefix, System.StringComparison.Ordinal))
                    continue;
                if (pair.Value is INeoAnimationPlayer player)
                {
                    players.Add(player);
                }
                remove.Add(pair.Key);
            }
            foreach (string key in remove)
            {
                animationClips.Remove(key);
                if (animationDefinitions.TryGetValue(
                        key,
                        out var definition))
                {
                    animationDefinitions.Remove(key);
                    definition.Dispose();
                }
            }
            foreach (INeoAnimationPlayer player in players)
            {
                player.StopFromCoordinator();
            }
        }

        internal void InvalidateAnimationClips()
        {
            foreach (object cached in new List<object>(animationClips.Values))
            {
                if (cached is INeoAnimationPlayer player)
                {
                    player.StopFromCoordinator();
                }
            }
            animationClips.Clear();
            // A variant handle is minted against this client's records, so it
            // is dropped on the same schedule a recompile drops clips.
            variantHandles.Clear();
            variantsByValueId = null;
            DisposeAnimationDefinitions();
            reportedAnimationChildSkips.Clear();
            reportedAnimationApplySkips.Clear();
        }

        private void DisposeAnimationDefinitions()
        {
            foreach (NeoAnimationDefinition definition in
                new List<NeoAnimationDefinition>(animationDefinitions.Values))
            {
                definition.Dispose();
            }
            animationDefinitions.Clear();
        }

        internal static void InvalidateAllAnimationClips()
        {
            foreach (NeoClient client in new List<NeoClient>(activeClients))
            {
                if (!client.isDisposed)
                    client.InvalidateAnimationClips();
            }
        }

        /// <summary>
        /// Fired whenever a save-side value row is added, replaced, or
        /// removed. The argument is the affected value id.
        /// Generated wrappers and runtime collection helpers use this as a
        /// coarse invalidation signal after <c>*Writable</c> mutations.
        /// </summary>
        internal event System.Action<string>? OnSaveValueChanged;
        internal event System.Action<NeoValueOwnership, string>? OnWritableValueChanged;
        /// <summary>
        /// Fired when the member-id keyed target of a Save/Session static
        /// member changes. Value-row mutations continue to use
        /// <see cref="OnWritableValueChanged"/>; this event covers rebinding,
        /// clearing, and restoring the authored target.
        /// </summary>
        internal event System.Action<NeoValueOwnership, string>? OnStaticBindingChanged;

        // --- Live auto-save (specs/live-save-sessions.md) -------------------
        // While a live session is active, every save-value write schedules an
        // automatic commit: the game never calls CommitAsync to stream into
        // its live snapshot. A short coalescing delay batches the burst of
        // writes a single frame/action produces into one serialize + stage;
        // the synchronizer's own debounce then throttles the network flush.
        private bool liveAutoCommitScheduled;
        private bool suppressLiveAutoCommit;
        internal double LiveAutoCommitDelaySeconds = 0.3;
        internal System.Func<double, Awaitable> LiveAutoCommitDelay = DefaultLiveAutoCommitDelay;

        /// <summary>Single chokepoint for save-value change notifications: raises
        /// the invalidation events and, in a live session, schedules the
        /// auto-commit that streams the change to the live snapshot.</summary>
        private void RaiseSaveValueChanged(string id, string? field = null)
        {
            OnSaveValueChanged?.Invoke(id);
            if (!suppressLiveAutoCommit && loader is NeoSaveSynchronizer synchronizer)
            {
                synchronizer.MarkDirtyValue(id, field);
            }
            ScheduleLiveAutoCommit();
        }

        private void RaiseSaveListenerChanged(string rootId, string ownerId)
        {
            if (!suppressLiveAutoCommit && loader is NeoSaveSynchronizer synchronizer)
                synchronizer.MarkDirtyListener(rootId, ownerId);
            ScheduleLiveAutoCommit();
        }

        private void ScheduleLiveAutoCommit()
        {
            if (liveAutoCommitScheduled || suppressLiveAutoCommit)
                return;
            if (loader is not NeoSaveSynchronizer synchronizer)
                return;
            if (!synchronizer.IsLiveSessionActive)
                return;
            liveAutoCommitScheduled = true;
            PublishLocalWritesPending();
            RunLiveAutoCommit();
        }

        /// <summary>Tells the synchronizer whether save writes are still
        /// unstaged, so it holds realtime revisions until they are.</summary>
        private void PublishLocalWritesPending()
        {
            if (loader is NeoSaveSynchronizer synchronizer)
                synchronizer.SetLocalWritesPending(IsCommitting);
        }

        /// <summary><c>async void</c> on purpose: fire-and-forget off a setter;
        /// never throws past its own catch.</summary>
        private async void RunLiveAutoCommit()
        {
            var handedOff = false;
            try
            {
                await LiveAutoCommitDelay(LiveAutoCommitDelaySeconds);
                if (loader is not NeoSaveSynchronizer synchronizer)
                    return;
                if (!synchronizer.IsLiveSessionActive)
                    return;
                // The commit is marked running before this call returns, and
                // captures no earlier than now: a later write schedules the
                // next auto-commit.
                var commit = CommitCoreAsync(replaceSnapshot: false, flushLiveImmediately: false);
                handedOff = true;
                liveAutoCommitScheduled = false;
                await commit;
            }
            catch (System.Exception exception)
            {
                Debug.LogWarning(
                    "[NeoCompose] Live auto-save failed; the change is still staged locally " +
                    $"and retries on the next save-value write. " +
                    $"{NeoDiagnostic.NameOf(exception)}: {exception.Message}");
            }
            finally
            {
                if (!handedOff)
                {
                    liveAutoCommitScheduled = false;
                    PublishLocalWritesPending();
                }
            }
        }

        private static async Awaitable DefaultLiveAutoCommitDelay(double seconds)
        {
            await Task.Delay(System.TimeSpan.FromSeconds(seconds));
        }

        internal void EnsureNotDisposed()
        {
            if (isDisposed)
            {
                throw new System.ObjectDisposedException(nameof(NeoClient));
            }
        }

        internal void RegisterDialogue(NeoDialogue dialogue)
        {
            EnsureNotDisposed();
            activeDialogues.Add(dialogue);
        }

        internal void UnregisterDialogue(NeoDialogue dialogue)
        {
            activeDialogues.Remove(dialogue);
        }

        protected ProjectData data;
        internal NeoClassHierarchy ClassHierarchy { get; private set; } = null!;
        internal NeoInternalRecordRelationGraph InternalRecordRelations { get; private set; } = null!;
        private IReadOnlyDictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>?
            generatedReadOnlyClassFactories;
        private IReadOnlyDictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>?
            generatedWritableClassFactories;
        private IReadOnlyDictionary<string, System.Func<NeoClient, NeoDetachedValue, bool, NeoGeneratedClassValue?>>? generatedDetachedClassFactories;

        public void RegisterGeneratedDetachedClassFactories(
            IReadOnlyDictionary<string, System.Func<NeoClient, NeoDetachedValue, bool, NeoGeneratedClassValue?>> factories)
        {
            generatedDetachedClassFactories = factories;
        }

        internal NeoGeneratedClassValue? OpenStoredChild(ObjectMemberValue parent, ClassMember field, FlatClone child)
        {
            if (generatedDetachedClassFactories is null || !generatedDetachedClassFactories.TryGetValue(child.Source.classId!, out var create))
                return null;
            return create(this, new NeoDetachedValue(parent, field, default), true);
        }

        internal NeoGeneratedClassValue? OpenStoredView(ObjectMemberValue row, ClassMember? field)
        {
            if (generatedDetachedClassFactories is null || !generatedDetachedClassFactories.TryGetValue(row.classId!, out var create))
                return null;
            var key = new NeoNodeKey(field?.RuntimeDeclarationIdentity ?? NeoGeneratedTypesSupport.UnplacedClassMemberId(row.classId!), row.id, NeoValueOwnership.Save);
            if (generatedValuesInternal.TryGetValue(key, out var existing))
                return existing.classId == row.classId ? existing : null;
            if (nodesInternal.ContainsKey(key))
                return null;
            return create(this, new NeoDetachedValue(row, field, key), true);
        }

        internal NeoGeneratedClassValue ResolveDetachedGeneratedClassValue(NeoScript.NeoScriptObject value)
        {
            if (!ReferenceEquals(value.client, this))
                throw new System.ArgumentException("Structured error belongs to another NeoClient.");
            if (value.view is { } view)
                return view;
            if (generatedDetachedClassFactories is null || !generatedDetachedClassFactories.TryGetValue(value.plan.classId, out var factory))
                throw new System.InvalidOperationException($"No generated detached factory for class '{value.plan.classId}'. Regenerate the Unity SDK.");
            return value.view = factory(this, value, true)
                ?? throw new System.InvalidOperationException("Generated detached factory returned no view.");
        }

        private readonly Dictionary<string, List<(Json.ClassTypeInfo Type, NeoGeneratedTypesSupport.InterfaceResolver Factory)>> generatedErrorFactories = new();

        /// <summary>Registers an explicit AOT-safe closed generic error construction.</summary>
        public void RegisterGeneratedErrorFactory(Json.ClassTypeInfo type, NeoGeneratedTypesSupport.InterfaceResolver factory)
        {
            if (type.typeArguments is null || type.typeArguments.Count == 0)
                throw new System.ArgumentException("An error factory requires complete closed type arguments.", nameof(type));
            var env = NeoGenericResolution.ResolveInstanceEnv(this, type.classId, null);
            var parameters = new HashSet<string>();
            foreach (var binding in env.Values)
                if (!binding.IsBound)
                    parameters.Add(binding.unboundParamId!);
            if (!parameters.SetEquals(type.typeArguments.Keys))
                throw new System.ArgumentException("An error factory must bind every open class parameter exactly once.", nameof(type));
            if (!generatedErrorFactories.TryGetValue(type.classId, out var factories))
                generatedErrorFactories[type.classId] = factories = new();
            for (int i = 0; i < factories.Count; i++)
                if (TypeInfoMatches(factories[i].Type, type))
                {
                    factories[i] = (type, factory);
                    return;
                }
            factories.Add((type, factory));
        }

        internal NeoGeneratedTypesSupport.InterfaceResolver? FindGeneratedErrorFactory(string classId, System.Func<Json.ClassTypeInfo, bool> matches)
        {
            if (generatedErrorFactories.TryGetValue(classId, out var factories))
                foreach (var entry in factories)
                    if (matches(entry.Type))
                        return entry.Factory;
            return null;
        }

        protected ProjectSaveData saveData;
        protected ProjectSaveData sessionData;
        // The user file's rows (P104 §4.3). Only a user client fills it.
        private ProjectSaveData userData;
        // The client whose User layer this one reads: the user client a save
        // client is attached to, or itself in a user client and a detached
        // save client, whose User layer is empty.
        private NeoClient userSource;
        private readonly INeoSaveLoader loader;

        /// <summary>
        /// The layer this client persists (P104 §4.2): User in a user client,
        /// Save otherwise.
        /// </summary>
        internal NeoValueOwnership PersistedOwnership
        {
            get;
        }
        internal bool IsUserClient => PersistedOwnership == NeoValueOwnership.User;
        private ProjectSaveData PersistedData => IsUserClient ? userData : saveData;
        private INeoLiveContentSource? liveContentSource;
        private JObject? committedSaveState;
        private JToken? committedSaveSemanticState;

        /// <summary>
        /// The origin of the change currently being applied; change handlers
        /// read this when dispatching so subscribers can tell local writes
        /// apart from externally-applied content.
        /// </summary>
        internal NeoChangeSource CurrentChangeSource { get; private set; } = NeoChangeSource.Local;
        public NeoSaveOptions SaveOptions
        {
            get;
        }
        internal NeoAssetDatabase? assetDatabase;
        private IReadOnlyDictionary<string, NeoNativeFunctionInvoker>? nativeFunctionInvokers;
        private IReadOnlyDictionary<string, NeoDeferredNativeFunctionInvoker>? deferredNativeFunctionInvokers;
        private static readonly object saveNameRandomLock = new();
        private static readonly System.Random saveNameRandom = new();
        private static readonly string[] saveNameAdjectives =
        {
            "wandering",
            "enduring",
            "brave",
            "curious",
            "lucky",
            "moonlit",
            "gentle",
            "nimble",
            "steadfast",
            "bright",
            "hidden",
            "wild",
        };
        private static readonly string[] saveNameNouns =
        {
            "cat",
            "mouse",
            "fox",
            "sparrow",
            "otter",
            "lantern",
            "comet",
            "river",
            "meadow",
            "acorn",
            "button",
            "cloud",
        };

        /// <summary>
        /// Constructs a client over an <see cref="INeoSaveLoader"/> (normally a
        /// <see cref="NeoSaveSynchronizer"/>). The project schema comes from
        /// <see cref="INeoSaveLoader.Schema"/>; <paramref name="loadedSaveContent"/> is
        /// the already-resolved active-save JSON (or null for a brand-new draft, in
        /// which case the client builds save defaults from the schema and persists
        /// nothing until the first <see cref="CommitAsync"/>). Use
        /// <see cref="NeoLoader.Load"/> to resolve the content asynchronously before
        /// constructing.
        /// </summary>
        public NeoClient(
            INeoSaveLoader loader,
            string? loadedSaveContent = null,
            NeoAssetDatabase? assetDatabase = null,
            NeoLocalization? localization = null,
            NeoSaveOptions? saveOptions = null)
            : this(loader, ReadSave(loadedSaveContent), assetDatabase, localization, saveOptions, false) { }

        private readonly bool loadedExistingSave;

        private NeoClient(INeoSaveLoader loader, ProjectSaveData? loadedSave,
            NeoAssetDatabase? assetDatabase, NeoLocalization? localization,
            NeoSaveOptions? saveOptions, bool deferReplay,
            NeoValueOwnership persisted = NeoValueOwnership.Save)
        {
            Random = new NeoScript.NeoRandom(() => InvalidateGetterMemoForRow(NeoScript.NeoRandomContract.Seed));
            this.loader = loader ?? throw new System.ArgumentNullException(nameof(loader));
            this.data = loader.Schema;
            PersistedOwnership = persisted;
            userSource = this;
            ValidateExportSchemaVersion(data.metadata);
            if (data.members is null || data.classes is null)
            {
                string missing = data.members is null ? "members" : "classes";
                throw new InvalidOperationException($"Project export is missing the required '{missing}' collection. Run `neo pull` and `neo export`.");
            }
            // Schema preparation is shared by all clients of this export.
            bool prepared = data.clientSchemaPrepared;
            authoredIndexes = data.authoredIndexes ??= new NeoAuthoredIndexes();
            if (!prepared)
            {
                NeoMemberShapeResolution.ResolveAll(data.members);
                NormalizeClassSchemas();
                ClearInheritedDefaultsThatDoNotFit();
                data.clientSchemaPrepared = true;
            }
            ClassHierarchy = authoredIndexes.hierarchy ??= new NeoClassHierarchy(data);
            InternalRecordRelations = new NeoInternalRecordRelationGraph(data, ClassHierarchy);
            // User data holds no world partitions (§4.2).
            if (!IsUserClient)
                AdoptStampedMainValueRows();
            SaveOptions = saveOptions ?? new NeoSaveOptions();
            this.assetDatabase = assetDatabase;
            Localization = localization ?? NeoLocalization.CreateEmpty(data.localization);
            if (!IsUserClient)
            {
                ValidateRootClassMember(data.project.rootAssetsMemberId, nameof(Project.rootAssetsMemberId));
                ValidateRootClassMember(data.project.rootSaveFileMemberId, nameof(Project.rootSaveFileMemberId));
                ValidateRootClassMember(data.project.rootSessionMemberId, nameof(Project.rootSessionMemberId));
            }
            ValidateRootClassMember(data.project.rootUserMemberId, nameof(Project.rootUserMemberId));
            loadedExistingSave = LoadSaveDataOrDefault(loadedSave);
            sessionData = BuildDefaultSessionData();
            if (loadedExistingSave)
                RebaseTileEdits(null, data.values);
            BuildMembershipIndex();
            // P127 §5.3: the walk collects the Lookup rows whose targets the
            // generic static check reads.
            GenericStaticIndex? genericStatics = prepared ? null : GenericStaticIndex.Of(data);
            if (genericStatics is not null)
                genericStaticLookupRows = new List<(string rowId, LookupMember member)>();
            BuildAuthoredOwnershipMap();
            if (genericStatics is not null)
            {
                ValidateGenericStaticBindings(genericStatics);
                genericStaticLookupRows = null;
            }
            ApplySaveFormatRevision(loadedExistingSave);
            InitializeSaveDefaults();
            InitializeSessionDefaults();
            if (IsUserClient)
            {
                // A user client has only the User root (§4.2).
                assets = null!;
                save = null!;
                session = null!;
            }
            else
            {
                assets = new(this, data.project.rootAssetsMemberId, null);
                save = new(this, data.project.rootSaveFileMemberId, null, NeoValueOwnership.Save);
                session = new(this, data.project.rootSessionMemberId, null, NeoValueOwnership.Session);
            }
            user = new(this, data.project.rootUserMemberId, null, NeoValueOwnership.User);
            virtualInstanceReplayReady = true;
            if (!deferReplay)
            {
                InitializeVirtualInstanceValues();
                FinishReplay();
                if (loadedExistingSave)
                    CaptureCommittedSaveState();
                PublishClient();
            }
        }

        internal static async Awaitable<NeoClient> CreateAsync(
            INeoSaveLoader loader, string? content, NeoAssetDatabase? assetDatabase,
            NeoLocalization localization, NeoSaveOptions? saveOptions,
            System.Threading.CancellationToken cancellationToken,
            NeoValueOwnership persisted = NeoValueOwnership.Save,
            NeoClient? userClient = null,
            LiveContentBuffer? liveContent = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Subscribe before leaving Unity so an update can't slip past the initial read.
            using var ownLiveContent = liveContent is null ? new LiveContentBuffer(loader) : null;
            bool background = Application.isPlaying && loader is NeoSaveSynchronizer { ReadsLocalFiles: true };
#if UNITY_WEBGL && !UNITY_EDITOR
            background = false;
#endif
            var parsed = background && !string.IsNullOrEmpty(content)
                ? await Task.Run(() => ReadSave(content), cancellationToken)
                : ReadSave(content);
            cancellationToken.ThrowIfCancellationRequested();
            if (saveOptions?.PreloadWorldPartitions == true)
            {
                await loader.Schema.valuePartitions.PreloadWorldsAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
            }
            var client = new NeoClient(
                loader, parsed, assetDatabase, localization, saveOptions, true, persisted);
            LiveContentBuffer live = liveContent ?? ownLiveContent!;
            try
            {
                // Replay reads User rows, so attach first (§4.3).
                if (userClient != null)
                    client.AttachUserClient(userClient);
                var maxMilliseconds = client.SaveOptions.InitializationBudget;
                await YieldInitializationAsync(cancellationToken);
                var budget = System.Diagnostics.Stopwatch.StartNew();
                foreach (var step in client.InitializeVirtualInstanceValuesSteps(true))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (budget.Elapsed.TotalMilliseconds < maxMilliseconds)
                        continue;
                    await YieldInitializationAsync(cancellationToken);
                    budget.Restart();
                }
                if (live.Latest != null)
                    client.ApplyExternalSaveContent(live.Latest);
                client.FinishReplay();
                if (client.loadedExistingSave)
                {
                    var capture = client.CaptureSave();
                    (client.committedSaveState, client.committedSaveSemanticState) = background
                        ? await Task.Run(() => BuildSaveBaseline(capture), cancellationToken)
                        : BuildSaveBaseline(capture);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                client.PublishClient();
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Keeps the latest snapshot a live content source raises, from the
        /// moment the save content is read until the client applies it.
        /// Live messages are complete snapshots, so only the latest matters.
        /// </summary>
        internal sealed class LiveContentBuffer : System.IDisposable
        {
            private readonly INeoLiveContentSource? source;

            public LiveContentBuffer(INeoSaveLoader loader)
            {
                source = loader as INeoLiveContentSource;
                if (source != null)
                    source.OnLiveContentChanged += Keep;
            }

            public string? Latest
            {
                get; private set;
            }

            private void Keep(string latest) => Latest = latest;

            public void Dispose()
            {
                if (source != null)
                    source.OnLiveContentChanged -= Keep;
            }
        }

        private static async Awaitable YieldInitializationAsync(
            System.Threading.CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Application.isPlaying)
                await Awaitable.NextFrameAsync(cancellationToken);
            else
                // Editor consumers have an update loop, but no player frames.
                await System.Threading.Tasks.Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
        }

        // Compiler/export invariants belong to schema diagnostics. Game load
        // normalizes the schema and checks its format, then checks dynamic
        // arguments and ownership at the operations that consume them.
        internal void ValidateSchemaContracts()
        {
            ValidateClassMemberPayload(data);
            ValidateReadOnlyMembers();
            ValidateStoredSequenceMembers();
            ValidateInternalRecordRelations(data);
            ValidateCallableMembers();
            ValidateConstructorRecords();
            ValidateVariantTypeArguments();
            NeoAnimationCompiler.ValidateProject(this);
        }

        private void FinishReplay()
        {
            // Sparse instances have replayed, so their saved rows have slots.
            initializationCompleted = true;
            try
            {
                PlaceUnplacedSaveRows();
            }
            catch (SaveRowRefusal refusal)
            {
                throw new NeoUnsupportedSaveFormatException(NeoSaveFormat.P127Revision, $"{refusal.Message} The save was not loaded.");
            }
            if (loader is NeoSaveSynchronizer saveSynchronizer)
                saveSynchronizer.PrepareSaveIdentity(PersistedData);
        }

        private void PublishClient()
        {
            if (loader is INeoLiveContentSource liveSource)
            {
                liveContentSource = liveSource;
                liveSource.OnLiveContentChanged += HandleLiveContentChanged;
            }
            Localization.RevisionChanged += InvalidateLocalizedReads;
            activeClients.Add(this);
        }

        private NeoScriptGridQueries? scriptGridQueries;
        public NeoScriptGridQueries ScriptGridQueries => scriptGridQueries ??= new NeoScriptGridQueries(this);

        /// <summary>Maps C# type arguments to NeoScript types for generic function calls.</summary>
        public NeoTypeArguments TypeArguments => typeArguments ??= new NeoTypeArguments(this);

        private NeoTypeArguments? typeArguments;

        public void Dispose()
        {
            if (isDisposed)
                return;
            StopScriptRuntime();
            isDisposed = true;
            ReleaseReplayScratch();
            Localization.RevisionChanged -= InvalidateLocalizedReads;
            activeClients.Remove(this);
            ForgetParkedEvaluation();
            DisposeGridLookupCaches();
            if (liveContentSource != null)
            {
                liveContentSource.OnLiveContentChanged -= HandleLiveContentChanged;
                liveContentSource = null;
            }
            DialoguesApi?.ClearRequests();
            foreach (var dialogue in activeDialogues.ToArray())
                dialogue.DisposeFromClient();
            activeDialogues.Clear();
            NeoDeferredFunctionBase[] directDeferredFunctions;
            lock (activeDirectDeferredFunctionsLock)
            {
                directDeferredFunctions = new NeoDeferredFunctionBase[activeDirectDeferredFunctions.Count];
                activeDirectDeferredFunctions.CopyTo(directDeferredFunctions);
                activeDirectDeferredFunctions.Clear();
            }
            foreach (NeoDeferredFunctionBase deferred in directDeferredFunctions)
            {
                deferred.DisposeFromOwner("NeoClient disposed");
            }
            lock (resolvedNSFunctionsLock)
            {
                resolvedNSFunctions.Clear();
                callableSignatures.Clear();
            }
            ClearDirectFunctionContexts();
            animationCoordinator.Dispose();
            animationClips.Clear();
            // A variant handle is minted against this client's records, so it
            // is dropped on the same schedule a recompile drops clips.
            variantHandles.Clear();
            variantsByValueId = null;
            DisposeAnimationDefinitions();
            reportedAnimationChildSkips.Clear();
            reportedAnimationApplySkips.Clear();
            // Release shared listeners before the nodes detach individually;
            // repeated removal from a large multicast delegate is quadratic.
            OnSaveValueChanged = null;
            OnWritableValueChanged = null;
            // Value nodes mirror these listeners, so drop them as well.
            foreach (var slot in rowIndex.Values)
            {
                if (slot.node is not { } node)
                    continue;
                node.subscribers = null;
                node.retainedRoot = null;
                // Shared project values can still reference this node after the save closes.
                if (node.unwrapMemo != null)
                    NeoScript.NSGetterEvaluator.UnwrapMemo.Release(node);
            }
            writableValueSubscriptions.Clear();
            OnStaticBindingChanged = null;
            assets?.Dispose();
            save?.Dispose();
            session?.Dispose();
            user?.Dispose();
            // Attached save clients keep reading the layer, unnotified (§4.3).
            DetachFromUserClient();
            attachedSaveClients.Clear();
            // Direct value/collection views can be registered without a root
            // parent. They share cached children and belong to this client too.
            foreach (var node in new List<NeoMember>(nodesInternal.Values))
                node.Dispose();
            // Direct reads can leave a registered view without a member node.
            // Its unopened child only belongs to the placement until it gets an id.
            var views = new List<NeoGeneratedClassValue>(generatedValuesInternal.Values);
            foreach (var row in pendingFields.Values)
                if (row.inlineFields?.pendingView is { } child)
                    views.Add(child);
            foreach (var view in views)
                if (!view.IsDisposed)
                    view.Dispose();
            getterSubscriptionsByRow.Clear();
            pendingGetterSubscriptions.Clear();
            pendingGetterArms.Clear();
            getterWatchersByRow.Clear();
            watchedTexts.Clear();
            fieldReadWatches.Clear();
            anyChangeWatches.Clear();
            ClearGetterBaselines();
            pendingGetterChanges.Clear();
            pendingGetterChangeSet.Clear();
            InvalidateGetterMemo();
        }

        internal bool TryGetMember<TMember>(string id, [NotNullWhen(true)] out TMember? member) where TMember : Member
        {
            if (data.members.TryGetValue(id, out var idMatch))
            {
                member = idMatch as TMember;
                return member is not null;
            }
            member = NeoTypeBindingViews.Member(id) as TMember;
            return member is not null;
        }

        /// <summary>This export's stored-type rules (P127 §1.3, §9.5).</summary>
        internal NeoTypeRules TypeRules => NeoTypeRules.Of(data);

        // The untyped lookup most callers make. Mono shares one generic body
        // across reference instantiations, so the generic overload's cast is
        // a runtime type lookup even when TMember is Member itself.
        internal bool TryGetMember(string id, [NotNullWhen(true)] out Member? member)
        {
            if (data.members.TryGetValue(id, out member))
                return member is not null;
            member = NeoTypeBindingViews.Member(id);
            return member is not null;
        }

        internal bool TryGetClass(string id, [NotNullWhen(true)] out NeoSchemaClass? schemaClass)
        {
            if (data.classes.TryGetValue(id, out var idMatch))
            {
                schemaClass = idMatch;
                return true;
            }
            schemaClass = null;
            return false;
        }

        /// <summary>
        /// P43 §6.2 — resolves a declared constructor record by id.
        /// </summary>
        internal bool TryGetConstructor(
            string id,
            [NotNullWhen(true)] out ConstructorRecord? record)
        {
            if (data.constructors is not null
                && data.constructors.TryGetValue(id, out var idMatch))
            {
                record = idMatch;
                return true;
            }
            record = null;
            return false;
        }

        /// <summary>
        /// P67 §9 — resolves a variant record by id.
        /// </summary>
        internal bool TryGetVariant(
            string id,
            [NotNullWhen(true)] out VariantRecord? record)
        {
            if (data.variants is not null
                && data.variants.TryGetValue(id, out var idMatch))
            {
                record = idMatch;
                return true;
            }
            record = null;
            return false;
        }

        internal bool TryGetInterface(
            string id,
            [NotNullWhen(true)] out Interface? declaration)
        {
            if (data.interfaces.TryGetValue(id, out var idMatch))
            {
                declaration = idMatch;
                return true;
            }
            declaration = null;
            return false;
        }

        internal Dictionary<string, SchemaPlacement?> ScriptSchemaPlacements { get; } = new();
        internal Dictionary<(string classId, string schemaKey), string?> ScriptCallableDispatch { get; } = new();
        /// <summary>The empty call stack every evaluator context starts from, so frames pushed onto it are shared.</summary>
        internal NeoScript.NSGetterEvaluator.Context.CallFrameStack EmptyCallFrames { get; } = NeoScript.NSGetterEvaluator.Context.CallFrameStack.CreateRoot();
        /// <summary>
        /// Identity of the schema resolutions cached against this client.
        /// Replaced whenever those caches are invalidated, so an IR site
        /// that cached a resolution notices with one reference comparison.
        /// </summary>
        internal object SchemaResolution { get; private set; } = new();

        // Row writes check stored equality indexes even when no script is running.
        internal NeoScript.NSGetterEvaluator.ComparerSchemaCache? Comparers;

        /// <summary><see cref="NeoInterfaceDispatch.Of"/>'s graph for <see cref="SchemaResolution"/>.</summary>
        internal NeoInterfaceDispatch? interfaceDispatch;

        // IR sites holding this client's resolutions. Clients share a
        // project's IR, so Dispose and invalidation clear them rather than
        // leave the IR holding this client's objects.
        private readonly HashSet<ISchemaResolutionSite> schemaResolutionSites = new();

        /// <summary>
        /// Records that <paramref name="site"/> now caches a resolution
        /// made under <see cref="SchemaResolution"/>. Sites call this only
        /// when they replace another resolution's cache.
        /// </summary>
        internal void RememberSchemaResolutionSite(ISchemaResolutionSite site)
        {
            lock (schemaResolutionSites)
                schemaResolutionSites.Add(site);
        }

        /// <summary>
        /// How many sites cache this client's resolutions. A site is IR or
        /// lives as long as it, so repeating a script leaves this unchanged.
        /// </summary>
        internal int SchemaResolutionSiteCount
        {
            get
            {
                lock (schemaResolutionSites)
                    return schemaResolutionSites.Count;
            }
        }

        /// <summary>
        /// Drops what evaluation parks outside this client for its next
        /// run: the pooled write target, the enum option arrays and the
        /// IR sites. Each reaches this client, and shared IR and static
        /// slots outlive it.
        /// </summary>
        private void ForgetParkedEvaluation()
        {
            NeoScriptExecutor.DropPooledWriteTarget();
            NeoScript.NSGetterEvaluator.ForgetEnumOptions();
            ForgetSchemaResolutionSites();
        }

        private void ForgetSchemaResolutionSites()
        {
            lock (schemaResolutionSites)
            {
                foreach (ISchemaResolutionSite site in schemaResolutionSites)
                    site.ForgetResolution();
                schemaResolutionSites.Clear();
            }
        }

        internal NeoScriptExecutionOptions? immediateScriptExecutionOptions;
        internal NeoScriptExecutionOptions? unityPropertyScriptExecutionOptions;
        internal NeoScriptExecutionOptions? directFunctionScriptExecutionOptions;
        private const int MaxPooledDirectFunctionContexts = 16;
        internal MergedSchemaEntry? ResolveInstanceSurfaceMember(string classId, string key) =>
            ResolveClassNode(classId).SurfaceMember(key);

        private bool scriptSchemaPlacementsBuilt;

        internal SchemaPlacement? FindSchemaPlacement(string memberId)
        {
            if (!scriptSchemaPlacementsBuilt)
            {
                foreach (var schemaClass in data.classes.Values)
                    if (schemaClass.schema is not null)
                        foreach (var field in schemaClass.schema)
                            ScriptSchemaPlacements.TryAdd(field.Value, new SchemaPlacement(schemaClass, field.Key));
                scriptSchemaPlacementsBuilt = true;
            }
            return ScriptSchemaPlacements.GetValueOrDefault(memberId);
        }

        private int animationFrameDepth;
        private int changeDeliveryDepth;
        private readonly HashSet<System.Action> pendingAnimationRenderUpdates = new();
        private readonly Stack<List<System.Action>> animationRenderSnapshots = new();

        // Unwrapped records, arrays, vectors and colours keep one CLR identity
        // across evaluations, so a getter that reads the same rows every frame
        // allocates no shapes. Each store change patches or evicts the rows it
        // touched; bulk changes (schema, save load, partitions, virtual
        // expansion, replay reclaim) drop the caches. A replay evaluates a
        // throwaway graph at deterministic ids, so it gets a private context.
        private NeoScript.NSGetterEvaluator.Context? sharedEvaluationContext;
        internal const int SharedRowCacheLimit = 8192;
        // Holds the frame stack every replay's private context runs on
        // during a load, which drops it when it ends. A replay is
        // synchronous: a nested one finishes before the root that started it
        // continues, so their frames stack like any other calls.
        private NeoScript.NSGetterEvaluator.Context? replayFrameFamily;
        internal NeoScript.NSGetterEvaluator.Context? ReplayFrameFamily => isInitializingVirtualInstanceValues
            ? replayFrameFamily ??= new NeoScript.NSGetterEvaluator.Context(this, null, null)
            : null;
#if NEO_COMPOSE_PROFILING
        private static readonly Unity.Profiling.ProfilerMarker EvaluationRowRefreshMarker = new("NeoCompose.Evaluation.RefreshRow");
#endif

        private void InvalidateSharedEvaluationContext()
        {
            sharedEvaluationContext = null;
            ClearDirectFunctionContexts();
        }

        // Bounds the row cache in place rather than replacing the shared
        // graph: a running script's context and the contexts it nests keep
        // one reverse index, so a record it holds still finds its row (#606).
        private static void BoundSharedRowCache(NeoScript.NSGetterEvaluator.Context shared)
        {
            if (shared.rowUnwrapCache.Count > SharedRowCacheLimit)
                NeoScript.NSGetterEvaluator.ClearRowUnwrapCache(shared);
        }

        // A stack in a plain array: List<T>.RemoveAt runs shared generic code
        // on every rent. Unlocked, like the contexts it holds: evaluation is
        // single-threaded. A rented context stays in the slot just above the
        // count, so returning it stores nothing: each array store pays a write
        // barrier. A context that never comes back stays reachable from that
        // slot until another return overwrites it or the pool clears.
        private readonly NeoScript.NSGetterEvaluator.Context?[] directFunctionContexts =
            new NeoScript.NSGetterEvaluator.Context?[MaxPooledDirectFunctionContexts];
        private int directFunctionContextCount;

        private void ClearDirectFunctionContexts()
        {
            System.Array.Clear(directFunctionContexts, 0, directFunctionContexts.Length);
            directFunctionContextCount = 0;
        }

        /// <param name="function">Whether a direct function call binds the context, which keeps the binding the last one left.</param>
        internal NeoScript.NSGetterEvaluator.Context RentDirectFunctionContext(NeoValueOwnership ownership, bool function = false)
        {
            if (departedReads != DepartedReads.None && departedNodes.Count != 0)
            {
                var departed = CreateGetterContext(ownership);
                departed.BindRoot(NeoScriptValueMarshaller.ResolveRoot(this, departed));
                return departed;
            }
            for (int i = directFunctionContextCount - 1; i >= 0; i--)
            {
                var context = directFunctionContexts[i]!;
                if (context.valueOwnership != ownership)
                    continue;
                int last = --directFunctionContextCount;
                if (i < last)
                {
                    System.Array.Copy(directFunctionContexts, i + 1, directFunctionContexts, i, last - i);
                    directFunctionContexts[last] = context;
                }
                // Replacing the shared graph empties the pool, and only
                // contexts on the current graph return to it, so a pooled
                // context always shares the current row cache.
                if (!isReplayingVirtualInstance)
                {
                    BoundSharedRowCache(context);
                    if (!function)
                        context.ClearFunctionBinding();
                    return context;
                }
                directFunctionContexts[last] = null;
            }
            var created = CreateGetterContext(ownership);
            created.BindRoot(NeoScriptValueMarshaller.ResolveRoot(this, created));
            return created;
        }

        internal void ReturnDirectFunctionContext(NeoScript.NSGetterEvaluator.Context context, object? result)
        {
            if (isDisposed || !context.allocationTracker.ReusableContext
                || context.allocationTracker.HasDeferredCompletion
                || context.allocationTracker.ActiveExecutionCount != 0
                || !IsContextFreeResult(result)
                || isReplayingVirtualInstance)
                return;
            context.ClearDirectInvocation();
            // A write callback may invalidate the graph while this frame is
            // checked out. Never put that old graph back into the pool.
            int count = directFunctionContextCount;
            if (sharedEvaluationContext is not null
                && ReferenceEquals(context.rowUnwrapCache, sharedEvaluationContext.rowUnwrapCache)
                && count < MaxPooledDirectFunctionContexts)
            {
                if (!ReferenceEquals(directFunctionContexts[count], context))
                    directFunctionContexts[count] = context;
                directFunctionContextCount = count + 1;
            }
        }

        /// <summary>
        /// A result that holds nothing of the frame that produced it. A
        /// detached object keeps only its tracker, whose generation already
        /// tells a later execution on the same tracker apart.
        /// </summary>
        // Most common first: NeoScript numbers are doubles, which a C# entry
        // point hands back as the declared int, float or double.
        private static bool IsContextFreeResult(object? result) =>
            IsScalarResult(result) || result is NeoScript.NeoScriptObject { attachedId: null };

        private static bool IsScalarResult(object? result) =>
            result is null or double or int or float or bool or string or long or byte or short or decimal;

        internal NeoScript.NSGetterEvaluator.Context CreateGetterContext(NeoValueOwnership ownership)
        {
            // A departure hook may read an older row with the same id as a live
            // replacement. Keep its unwraps out of the live context pool/cache.
            if (isReplayingVirtualInstance || (departedReads != DepartedReads.None && departedNodes.Count != 0))
                return new NeoScript.NSGetterEvaluator.Context(this, null, null, valueOwnership: ownership);
            var shared = sharedEvaluationContext;
            if (shared is null)
                shared = sharedEvaluationContext = new NeoScript.NSGetterEvaluator.Context(this, null, null);
            else
                BoundSharedRowCache(shared);
            var context = new NeoScript.NSGetterEvaluator.Context(this, null, null,
                valueOwnership: ownership,
                rowUnwrapCache: shared.rowUnwrapCache,
                rowReverseIndex: shared.rowReverseIndex);
            context.ShareFrames(shared);
            return context;
        }

        private void RefreshSharedEvaluationRow(NeoValueOwnership ownership, string valueId, NeoWritePlan? plan = null)
        {
            NeoScript.NSGetterEvaluator.InvalidateStoredEquality(this, ownership, valueId);
            var shared = sharedEvaluationContext;
            if (shared is null)
                return;
#if NEO_COMPOSE_PROFILING
            using var marker = EvaluationRowRefreshMarker.Auto();
#endif
            // Most writes change a row no evaluation unwrapped: skip reading it.
            if (!NeoScript.NSGetterEvaluator.MayCacheRow(shared, ownership, valueId))
                return;
            if (TryGetValue(ownership, valueId, out MemberValue? row))
                NeoScript.NSGetterEvaluator.RefreshCachedRowAfterWrite(row, shared, ownership);
            else if (plan is not null
                && (ownership == NeoValueOwnership.Session ? PersistedOwnership : NeoValueOwnership.Session) is var target
                && plan.Rows.TryGetValue((target, valueId), out var moved)
                && moved is { IsRemoved: false }
                && HasWritableValue(target, valueId))
            {
                // A move between stores removes the row but not its identity.
                // Retarget aliases before eviction would erase their provenance.
                NeoScript.NSGetterEvaluator.RetargetCachedRowAfterShadow(
                    shared, null, ownership, valueId, target, valueId);
            }
            else
                NeoScript.NSGetterEvaluator.EvictCachedRow(shared, ownership, valueId);
        }

        /// <summary>Drops a row whose effective value changed without a commit (virtual expansion, replay reclaim).</summary>
        private void EvictSharedEvaluationRow(string valueId)
        {
            var shared = sharedEvaluationContext;
            if (shared is null)
                return;
            NeoScript.NSGetterEvaluator.EvictAllStores(shared, valueId);
        }

        internal void BeginAnimationFrame() => animationFrameDepth++;

        internal void EndAnimationFrame()
        {
            if (--animationFrameDepth == 0)
                FlushAnimationRendering();
        }

        /// <summary>
        /// Holds rendering while one batch of changes is delivered, so each
        /// rendered object refreshes once for all of them.
        /// </summary>
        private void BeginChangeDelivery() => changeDeliveryDepth++;

        /// <summary>
        /// Renders what the delivery changed before its caller continues,
        /// unless an animation frame renders it when the frame ends.
        /// </summary>
        private void EndChangeDelivery()
        {
            changeDeliveryDepth--;
            if (animationFrameDepth == 0)
                FlushAnimationRendering();
        }

        private void FlushAnimationRendering()
        {
            if (pendingAnimationRenderUpdates.Count == 0)
                return;
            var pending = animationRenderSnapshots.Count > 0
                ? animationRenderSnapshots.Pop() : new List<System.Action>();
            pending.AddRange(pendingAnimationRenderUpdates);
            pendingAnimationRenderUpdates.Clear();
            List<System.Exception>? failures = null;
            try
            {
                // One object failing to render must not leave the others stale.
                foreach (System.Action update in pending)
                {
                    try
                    {
                        update();
                    }
                    catch (System.Exception exception)
                    {
                        (failures ??= new List<System.Exception>()).Add(exception);
                    }
                }
            }
            finally
            {
                pending.Clear();
                // Reentrant rendering needs independent snapshots. Large bursts
                // need not become permanently retained client storage.
                if (pending.Capacity <= 256 && animationRenderSnapshots.Count < 4)
                    animationRenderSnapshots.Push(pending);
            }
            if (failures is not null)
                throw failures.Count == 1 ? failures[0] : new System.AggregateException(failures);
        }

        internal void RefreshAnimationRendering(System.Action update)
        {
            if (animationFrameDepth == 0 && changeDeliveryDepth == 0)
                update();
            else
                pendingAnimationRenderUpdates.Add(update);
        }

        // Only a capture that accepts reads through native wrappers sets this.
        // Recording every held field during constructor replay would make the
        // result depend on the SDK's own bookkeeping reads.
        internal HashSet<string>? HeldMemberReads;

        private HashSet<string>? currentCapturedValueReads;
        private HashSet<string>? capturedValueReads
        {
            get => currentCapturedValueReads;
            set => SetReadScope(ref currentCapturedValueReads, value);
        }
        // Stands in for a capture whose ids nothing reads back, such as a
        // replay root's with no capture around it. It stays empty: it only
        // keeps a capture open for the code that checks for one.
        private readonly HashSet<string> unreadValueReads = new();

        /// <summary>The open capture's set, or null when nothing reads its ids back.</summary>
        private HashSet<string>? ConsumedValueReads =>
            ReferenceEquals(capturedValueReads, unreadValueReads) ? null : capturedValueReads;

        internal ValueReadCapture CaptureValueReads(HashSet<string> reads) => new(this, reads, true);
        internal ValueReadCapture SuppressValueReads() => new(this, null, false);

        internal readonly struct ValueReadCapture : System.IDisposable
        {
            private readonly NeoClient client;
            private readonly HashSet<string>? previous;
            private readonly HashSet<string>? reads;
            private readonly bool propagate;

            internal ValueReadCapture(NeoClient client, HashSet<string>? reads, bool propagate)
            {
                this.client = client;
                previous = client.capturedValueReads;
                this.reads = reads;
                this.propagate = propagate;
                client.capturedValueReads = reads;
            }

            public void Dispose()
            {
                client.capturedValueReads = previous;
                if (propagate && reads is not null && client.ConsumedValueReads is { } consumed)
                    consumed.UnionWith(reads);
                // Effects a write inside the capture queued run once it ends.
                client.DrainDeferredEffects();
            }
        }

        internal bool TryGetValue<TValue>(string id, [NotNullWhen(true)] out TValue? value) where TValue : MemberValue
        {
            if (replayDefaultGraph != null && TryGetReplayDefaultRow(id, out MemberValue? staged))
            {
                value = staged as TValue;
                return value is not null;
            }

            if (candidateReplay?.Allocations.TryGetValue(id, out MemberValue? allocated) == true)
            {
                value = allocated as TValue;
                return value is not null;
            }

            if (candidateReadPlan is null)
            {
                NeoValueNode? node = null;
                if (ObserveValue(id, ref node, null) is { } pending)
                {
                    value = pending as TValue;
                    return value is not null;
                }
                return TryGetCommittedValue(id, node, out value);
            }
            NoteValueRead(id);
            value = candidateReadPlan.Resolve(id) as TValue;
            return value is not null;
        }

        /// <summary>
        /// <see cref="TryGetValue{TValue}(string, out TValue)"/> through a
        /// node the caller keeps, so an ownership read and an unwrap of the
        /// same row share one id lookup. Overlays take the id path. The row
        /// comes back rather than through an out parameter, which would cost
        /// a GC write barrier on every read.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal MemberValue? ReadValue(string id, ref NeoValueNode? node)
        {
            if (RequiresObservation(id, node))
                return ReadObservedValue(id, ref node);
            if (node is not { live: true })
                node = ValueNode(id);
            return node?.session ?? node?.save ?? node?.user ?? node?.Asset(data) ?? node?.virtualRow;
        }

        // Every replay, pending removal and value capture owns a scope.
        // A batch alone has nothing to observe on a live, untouched row.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private bool RequiresObservation(string id, NeoValueNode? node)
        {
            System.Diagnostics.Debug.Assert(node is not { live: true } || node.id == id);
            return readScopes != 0 && (readScopes != 1 || scriptWriteBatch is not { } batch
                || node is not { live: true } || batch.Marked(node));
        }

        private bool ReadsCandidate => candidateReplay != null || candidateReadPlan != null;

        // Constructor reads may also supply temporary defaults during replay.
        private bool ReadsConstruction => replayDefaultGraph != null || isReplayingVirtualInstance;

        private MemberValue? ReadObservedValue(string id, ref NeoValueNode? node)
        {
            if (ReadsCandidate)
            {
                TryGetValue(id, out MemberValue? overlaid);
                return overlaid;
            }
            if (replayDefaultGraph != null && TryGetReplayDefaultRow(id, out MemberValue? staged))
                return staged;
            if (ObserveValue(id, ref node, null) is { } pending)
                return pending;
            return node?.session ?? node?.save ?? node?.user ?? node?.Asset(data) ?? CommittedVirtualRow(id, node);
        }

        internal bool TryGetCommittedValue<TValue>(string id, [NotNullWhen(true)] out TValue? value) where TValue : MemberValue
        {
            NoteValueRead(id);
            return TryGetCommittedValue(id, ValueNode(id), out value);
        }

        private bool TryGetCommittedValue<TValue>(string id, NeoValueNode? node, [NotNullWhen(true)] out TValue? value) where TValue : MemberValue
        {
            if (node?.session is TValue session)
            {
                value = session;
                return true;
            }
            if (node?.save is TValue save)
            {
                value = save;
                return true;
            }
            if (node?.user is TValue user)
            {
                value = user;
                return true;
            }
            if (node?.Asset(data) is TValue asset)
            {
                value = asset;
                return true;
            }
            if (CommittedVirtualRow(id, node) is TValue typedVirtual)
            {
                value = typedVirtual;
                return true;
            }
            value = null;
            return false;
        }

        // Virtual rows answer from the node unless a candidate replay
        // overlays them.
        private MemberValue? CommittedVirtualRow(string id, NeoValueNode? node)
        {
            if (candidateReplay is not null)
                return TryResolveVirtualValue(id, out var row) ? row : null;
            return replayDefaultGraph != null && TryGetReplayDefaultVirtualRow(id, out var projected) ? projected : node?.virtualRow;
        }

        internal bool TryGetValue<TValue>(
            NeoValueOwnership ownership, string id,
            [NotNullWhen(true)] out TValue? value) where TValue : MemberValue
        {
            TryGetValue(ownership, id, out MemberValue? row);
            value = row as TValue;
            return value is not null;
        }

        // The owned reads are implemented on MemberValue: Mono shares one
        // generic body across reference instantiations, so each `as TValue`
        // inside it is a runtime type lookup. Typed callers cast once.
        internal bool TryGetValue(
            NeoValueOwnership ownership, string id,
            [NotNullWhen(true)] out MemberValue? value)
        {
            // Once published, a Session row wins over the initializer's
            // staged default. Read it without making a node for a temporary
            // id. A plan with no rows also falls through to this store.
            if (isReplayingVirtualInstance && ownership == NeoValueOwnership.Session
                && candidateReplay is null && (candidateReadPlan is null || candidateReadPlan.Rows.Count == 0)
                && scriptWriteBatch is null && departedNodes.Count == 0
                && ActiveSequenceOwners is null && getterValueReadCapture is null
                && sessionData.values.TryGetValue(id, out value) && !value.IsRemoved)
            {
                NoteValueRead(id);
                if (VerifiesReplayShortcuts && !(TryGetStagedOrCommittedValue(ownership, id, out MemberValue? full) && ReferenceEquals(full, value)))
                    throw new InvalidOperationException($"Published Session row '{id}' is not the row a full read returns.");
                return true;
            }
            return TryGetStagedOrCommittedValue(ownership, id, out value);
        }

        private bool TryGetStagedOrCommittedValue(
            NeoValueOwnership ownership, string id,
            [NotNullWhen(true)] out MemberValue? value)
        {
            if (TryGetReplayDefaultRow(id, out value))
                return true;

            if (candidateReplay?.Allocations.TryGetValue(id, out MemberValue? allocated) == true)
            {
                value = allocated;
                return value is not null;
            }

            if (candidateReadPlan is null)
            {
                NeoValueNode? node = null;
                value = ObserveValue(id, ref node, ownership) ?? CommittedRow(ownership, id, node);
                return value is not null;
            }
            NoteValueRead(id);
            value = candidateReadPlan.Resolve(ownership, id);
            return value is not null;
        }

        /// <summary>
        /// <see cref="TryGetValue(NeoValueOwnership, string, out MemberValue)"/>
        /// through a node the caller keeps, so repeated reads of one row
        /// look its id up once. Overlays take the id path. The row comes
        /// back rather than through an out parameter, which would cost a GC
        /// write barrier on every read.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal MemberValue? ReadValue(NeoValueOwnership ownership, string id, ref NeoValueNode? node)
        {
            if (RequiresObservation(id, node))
                return ReadObservedValue(ownership, id, ref node);
            if (node is not { live: true })
                node = ValueNode(id);
            return CommittedRow(ownership, id, node);
        }

        private MemberValue? ReadObservedValue(NeoValueOwnership ownership, string id, ref NeoValueNode? node)
        {
            if (ReadsCandidate)
            {
                TryGetValue(ownership, id, out MemberValue? overlaid);
                return overlaid;
            }
            if (replayDefaultGraph != null && TryGetReplayDefaultRow(id, out MemberValue? staged))
                return staged;
            return ObserveValue(id, ref node, ownership) ?? CommittedRow(ownership, id, node);
        }

        /// <summary>
        /// The row <paramref name="ownership"/>'s store holds at
        /// <paramref name="id"/>, or its asset row for an Asset read, through
        /// a node the caller keeps; null when the store holds none. A
        /// collection snapshot reads each entry's current row this way.
        /// </summary>
        internal MemberValue? ReadOwnRow(NeoValueOwnership ownership, string id, ref NeoValueNode? node)
        {
            if (node is { live: true } && ownership != NeoValueOwnership.Asset && !RequiresObservation(id, node))
                return StoredRow(node, ownership);
            if (ReadsCandidate)
            {
                return (ownership == NeoValueOwnership.Asset || HasWritableValue(ownership, id))
                    && TryGetValue(ownership, id, out MemberValue? overlaid)
                        ? overlaid
                        : null;
            }
            // Resolve visibility before selecting the entry. A retained
            // snapshot is only a fallback when its store no longer has it.
            if (BindForRead(id, ref node, ownership) is { } pending)
                return pending;
            MemberValue? row = ownership == NeoValueOwnership.Asset
                ? CommittedRow(ownership, id, node)
                : StoredRow(node, ownership);
            if (readScopes != 0 && (row is not null || ownership == NeoValueOwnership.Asset))
                CaptureCommittedRead(id);
            return row;
        }

        internal bool TryGetCommittedValue<TValue>(
            NeoValueOwnership ownership,
            string id,
            [NotNullWhen(true)] out TValue? value) where TValue : MemberValue
        {
            TryGetCommittedValue(ownership, id, out MemberValue? row);
            value = row as TValue;
            return value is not null;
        }

        internal bool TryGetCommittedValue(
            NeoValueOwnership ownership,
            string id,
            [NotNullWhen(true)] out MemberValue? value)
        {
            NoteValueRead(id);
            value = CommittedRow(ownership, id, ValueNode(id));
            return value is not null;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private MemberValue? CommittedRow(NeoValueOwnership ownership, string id, NeoValueNode? node)
        {
            if (node != null)
            {
                if ((StoredRow(node, ownership) ?? node.Asset(data)) is { } stored)
                    return stored;
                if (replayDefaultGraph == null && candidateReplay == null)
                    return node.virtualOwnership == ownership || node.virtualOwnership == NeoValueOwnership.Asset
                        ? node.virtualRow : null;
            }
            return ProjectedVirtualRow(ownership, id, node);
        }

        private MemberValue? ProjectedVirtualRow(NeoValueOwnership ownership, string id, NeoValueNode? node)
        {
            // A virtual row belongs to the store its instance root belongs to,
            // and reads fall through to assets exactly like the authored lookup
            // above: a Save- or Session-scoped read that misses its own store
            // still sees asset content, because assets underlie every graph.
            // What stays refused is the reverse — answering an Asset-scoped
            // read with a Save- or Session-owned row, which would leak a
            // writable graph into a caller that asked to stay in assets.
            if (CommittedVirtualRow(id, node) is { } virtualRow)
            {
                NeoValueOwnership virtualOwnership = node?.virtualOwnership ?? default;
                if ((replayDefaultGraph is not null || candidateReplay is not null)
                    && !TryResolveVirtualOwnership(id, out virtualOwnership))
                    return null;
                if (virtualOwnership == ownership
                    || virtualOwnership == NeoValueOwnership.Asset)
                    return virtualRow;
            }
            return null;
        }

        // Authored ownership is the per-value effective storage
        // (specs/member-storage.md §2): every authored value id maps to the
        // writable graph it belongs to, resolved positionally from the three
        // stamped roots with each member's declared storage (resolved
        // through the extends chain) overriding the inherited context. A
        // *sparse* overlay can therefore answer "is this value writable
        // here?" before the value has been shadowed into the writable store
        // (runtime-minted ids are caught by store membership below). Only
        // Save/Session entries are recorded — Immutable-effective values fall
        // through to the Asset default.
        // The authored indexes are shared by every client of `data` (P104 §4.2).
        private NeoAuthoredIndexes authoredIndexes = null!;
        internal NeoAuthoredIndexes AuthoredIndexes => authoredIndexes;
        private Dictionary<string, NeoValueOwnership> authoredOwnership => authoredIndexes.ownership;
        private Dictionary<string, NeoValueOwnership> authoredStorageRoots => authoredIndexes.storageRoots;
        // Set once the constructor's pass has run. A partition load/unload
        // after that point changes which authored rows are reachable, so it
        // rebuilds the map; a load DURING construction (a world grid in the
        // root tree auto-loads from wrapper construction) is covered by the
        // constructor's own pass and must not walk half-initialized state.
        private bool authoredOwnershipBuilt;
        // Moves whenever the map is rebuilt, so a value node's copy of its
        // entry knows when to read the map again.
        private int authoredOwnershipEpoch
        {
            get => authoredIndexes.ownershipEpoch;
            set => authoredIndexes.ownershipEpoch = value;
        }

        /// <summary>
        /// Classifies every authored row reachable from the three root
        /// members (plus static and schema-default roots) by the storage its
        /// placement declares.
        /// Loading an isolated partition can resume this walk at its missing
        /// slots. Unloading or crossing into an existing graph rebuilds it.
        /// </summary>
        private void BuildAuthoredOwnershipMap()
        {
            // Another client of `data` built it, and keeps it current.
            if (!authoredOwnershipBuilt && authoredIndexes.ownershipBuilt)
            {
                authoredOwnershipBuilt = true;
                return;
            }
            authoredOwnershipEpoch++;
            authoredOwnership.Clear();
            authoredStorageRoots.Clear();
            authoredIndexes.storedSlots.Clear();
            authoredIndexes.missingSlots.Clear();
            var visited = new HashSet<(NeoValueOwnership, string?, string)>();
            MarkAuthoredOwnership(data.project.rootAssetsMemberId, NeoValueOwnership.Asset, visited);
            MarkAuthoredOwnership(data.project.rootSaveFileMemberId, NeoValueOwnership.Save, visited);
            MarkAuthoredOwnership(data.project.rootSessionMemberId, NeoValueOwnership.Session, visited);
            MarkAuthoredOwnership(data.project.rootUserMemberId, NeoValueOwnership.User, visited);
            foreach (Member member in data.members.Values)
            {
                if (member.valueId is null)
                    continue;
                if (member.Modifier == NeoMemberModifierKind.Static)
                {
                    WalkAuthoredOwnership(
                        member.valueId,
                        member,
                        ResolveStaticOwnership(member),
                        visited);
                    continue;
                }

                // A schema member's authored default can be absent from its
                // containing object row and therefore unreachable from the
                // three root maps above. Walk it as an Asset-context root so
                // explicit member storage and concrete Class storage
                // can establish a fixed writable subtree. Pure inherited
                // defaults remain Asset here and are still classified from
                // their actual Save/Session placement when that path exists.
                WalkAuthoredOwnership(
                    member.valueId,
                    member,
                    NeoValueOwnership.Asset,
                    visited);
            }
            authoredOwnershipBuilt = true;
            authoredIndexes.ownershipBuilt = true;
            authoredOwnershipEpoch++;
        }

        private void MarkAuthoredOwnership(
            string rootMemberId,
            NeoValueOwnership ownership,
            HashSet<(NeoValueOwnership, string?, string)> visited)
        {
            if (!data.members.TryGetValue(rootMemberId, out var rootMember)
                || rootMember.valueId is null)
            {
                return;
            }
            WalkAuthoredOwnership(rootMember.valueId, rootMember, ownership, visited);
        }

        /// <param name="parentRow">The row that links this one, whose generic environment a box's slot resolves in.</param>
        /// <param name="parentMember">The slot <paramref name="parentRow"/> fills.</param>
        private bool WalkAuthoredOwnership(
            string valueId,
            Member? member,
            NeoValueOwnership inherited,
            HashSet<(NeoValueOwnership, string?, string)> visited,
            MemberValue? parentRow = null,
            Member? parentMember = null,
            IReadOnlyDictionary<string, MemberValue>? added = null)
        {
            NeoValueOwnership effective =
                ChildOwnership(member, inherited);
            if (!data.values.TryGetValue(valueId, out var row))
            {
                if (data.valuePartitions.Count != 0)
                    authoredIndexes.missingSlots.Add((valueId, member, inherited, parentRow, parentMember));
                return true;
            }
            if (added is not null && !added.ContainsKey(valueId))
                return false;
            // P127 §12.1: a stored float's symbol string reads as a string
            // row. Only the slot tells a float from a decimal or a string.
            if (member is FloatMember && TryDecodeFloatSymbolRow(row, out NumberMemberValue? number))
                data.values[valueId] = row = number;
            if (member is not null
                && TypeRules.SlotViolation(member, row, new NeoSlotContext(this, parentRow, parentMember)) is string slotViolation)
                throw new InvalidOperationException($"NeoClient: Stored {slotViolation} Run `neo pull` and `neo export`.");
            if (genericStaticLookupRows is not null && member is LookupMember lookup)
                genericStaticLookupRows.Add((valueId, lookup));
            if (row is ObjectMemberValue obj
                && obj.classId is string runtimeClassId
                && TryResolveSchemaClassAllowedOwnership(runtimeClassId, out NeoValueOwnership typeOwnership))
            {
                effective = typeOwnership;
            }
            if (!visited.Add((effective, member?.id, valueId)))
                return true;
            if (effective != NeoValueOwnership.Asset)
            {
                authoredOwnership[valueId] = effective;
                if (effective != inherited)
                    authoredStorageRoots[valueId] = effective;
                if (member is not null && effective is NeoValueOwnership.Save or NeoValueOwnership.User)
                    authoredIndexes.storedSlots.TryAdd(valueId, member);
            }
            foreach (var child in EnumerateOwnedChildLinks(row, member))
            {
                if (!WalkAuthoredOwnership(child.valueId, child.member, effective, visited, row, member, added))
                    return false;
            }
            // Unordered lists store only a presence discriminator. Their owned
            // entries are indexed by containerId, not listed in the array body.
            // Use authored membership here: writable overlays are classified by
            // their own stores and must not change the defaults' ownership map.
            if (member is ListMember list && IsUnorderedList(list)
                && row is ArrayMemberValue { value: not null }
                && authoredEntriesByContainer.TryGetValue(valueId, out var entries))
            {
                Member? entryMember = TryResolveCollectionEntryMember(list, row);
                foreach (string entryId in entries)
                    if (!WalkAuthoredOwnership(entryId, entryMember, effective, visited, row, member, added))
                        return false;
            }
            return true;
        }

        private bool ExtendAuthoredOwnership(IReadOnlyDictionary<string, MemberValue> rows)
        {
            // An unordered list can gain entries without a field naming them.
            // An existing container therefore needs the full traversal.
            foreach (var row in rows.Values)
                if (row.containerId is { } container && !rows.ContainsKey(container))
                    return false;

            authoredOwnershipEpoch++;
            var visited = new HashSet<(NeoValueOwnership, string?, string)>();
            var missing = authoredIndexes.missingSlots;
            authoredIndexes.missingSlots = new(missing.Count);
            foreach (var slot in missing)
            {
                if (!rows.ContainsKey(slot.id))
                    authoredIndexes.missingSlots.Add(slot);
                else if (!WalkAuthoredOwnership(slot.id, slot.member, slot.inherited,
                    visited, slot.parent, slot.parentMember, rows))
                    return false;
            }
            authoredOwnershipEpoch++;
            return true;
        }

        internal bool IsImmutableAsset(MemberValue row) =>
            row is ObjectMemberValue { classId: string classId }
            && data.values.TryGetValue(row.id, out var authored) && ReferenceEquals(row, authored)
            && TryResolveSchemaClassAllowedOwnership(classId, out var allowed) && allowed == NeoValueOwnership.Asset;

        internal bool IsAuthoredClassOwnedBy(string id, NeoValueOwnership ownership) =>
            data.values.TryGetValue(id, out var row) && row is ObjectMemberValue { classId: string classId }
            && TryResolveSchemaClassAllowedOwnership(classId, out var allowed) && allowed == ownership;

        internal bool TryResolveSchemaClassAllowedOwnership(
            string classId,
            out NeoValueOwnership ownership)
        {
            var declared = ResolveClassNode(classId).AllowedStorage;
            ownership = declared ?? NeoValueOwnership.Asset;
            return declared.HasValue;
        }

        /// <summary>
        /// Declared storage of a member resolved through its
        /// <see cref="Member.extendsMemberId"/> chain (capped) —
        /// mirrors the TS-side <c>declaredMemberStorage</c>.
        /// </summary>
        internal NeoMemberStorage DeclaredStorage(Member member)
        {
            return NeoMemberStorageResolution.Validate(member.Storage);
        }

        /// <summary>
        /// The ownership of a member's value under a parent (P93 §1.2). A
        /// null member (an unkeyed entry) inherits the parent.
        /// </summary>
        internal NeoValueOwnership ChildOwnership(Member? member, NeoValueOwnership parent)
        {
            // ChildOwnership's own switch rejects an unknown ordinal, so this
            // per-read path skips DeclaredStorage's validation pass.
            return member is null
                ? parent
                : NeoMemberStorageResolution.ChildOwnership(member.Storage, parent);
        }

        /// <summary>
        /// Fresh constructor graphs live wholly in Session until adoption.
        /// A stored or authored row still follows its declared placement storage.
        /// </summary>
        internal NeoValueOwnership ChildValueOwnership(Member? member, NeoValueOwnership parent, string? valueId)
        {
            NeoValueOwnership declared = ChildOwnership(member, parent);
            return parent == NeoValueOwnership.Session ? ConstructionOwnership(declared, valueId) : declared;
        }

        internal NeoValueOwnership ConstructionOwnership(NeoValueOwnership declared, string? valueId)
        {
            // A Save slot can take a row an unplaced Session slot still holds.
            if (declared == NeoValueOwnership.Session)
                return valueId is not null && IsSharedIntoSave(valueId) ? PersistedOwnership : declared;
            if (declared == NeoValueOwnership.Asset || valueId is null)
                return declared;
            if (candidateReplay?.Allocations.ContainsKey(valueId) == true)
                return NeoValueOwnership.Session;
            var node = ValueNode(valueId);
            return node is { live: true, session: not null, save: null, user: null, virtualRow: null }
                && node.Asset(data) is null
                    ? NeoValueOwnership.Session
                    : declared;
        }

        /// <summary>
        /// Ownership a declared storage pins, or null when the placement
        /// parent decides (Inherit and Writable).
        /// </summary>
        internal NeoValueOwnership? ConcreteDeclaredOwnership(Member member)
        {
            return NeoMemberStorageResolution.ToOwnership(DeclaredStorage(member));
        }

        /// <summary>
        /// Resolves a member's canonical storage-partition declaration
        /// through its override chain. Unlike runtime storage ownership, an
        /// explicit <c>"inherit"</c> is itself a declaration and therefore
        /// stops override-chain lookup.
        /// </summary>
        internal string DeclaredStorageKey(Member member)
        {
            string? storageKey = member.storageKey;
            return storageKey is null
                ? "inherit"
                : NormalizeStorageKey(storageKey);
        }

        /// <summary>
        /// Resolves the partition stamp for a newly created value at one
        /// schema placement boundary. <c>$parent</c> is the id of whatever
        /// owns the member: the placement parent's value, or the declaring
        /// class of a static member.
        /// </summary>
        internal string? ResolveCreatedValueMapKey(
            Member member,
            string? parentMapKey,
            string? parentId)
        {
            if (member.extendsMemberId is null
                && member.storageKey is null)
            {
                return NormalizeMapKey(parentMapKey);
            }
            string declaration = DeclaredStorageKey(member);
            if (declaration == "inherit")
                return NormalizeMapKey(parentMapKey);
            if (declaration == "main")
                return null;
            if (!declaration.Contains('$'))
                return NormalizeMapKey(declaration);
            const string parentToken = "$parent";
            string[] parts = declaration.Split(':');
            for (int i = 0; i < parts.Length; i++)
            {
                if (!parts[i].Contains('$'))
                    continue;
                if (parts[i] != parentToken)
                {
                    throw new System.InvalidOperationException(
                        $"Storage key '{declaration}' on member '{member.name}' has an unknown token '{parts[i]}'.");
                }
                if (string.IsNullOrEmpty(parentId))
                {
                    throw new System.InvalidOperationException(
                        $"Storage key '{declaration}' on member '{member.name}' references {parentToken}, but the member has no placement parent.");
                }
                parts[i] = parentId!;
            }
            return NormalizeMapKey(string.Join(":", parts));
        }

        private bool ImplementsStaticInterfaceMember(string memberId)
        {
            foreach (var owner in data.interfaces.Values)
                if (HasInterfaceImplementation(owner, memberId, staticOnly: true))
                    return true;
            return false;
        }

        private static bool HasInterfaceImplementation(Interface owner, string memberId, bool staticOnly)
        {
            foreach (var declaration in owner.members.Values)
                if ((!staticOnly || declaration.IsStatic) && declaration.implementationMemberId == memberId)
                    return true;
            return false;
        }

        internal string? ResolveStaticMapKey(Member member)
        {
            if (member.Modifier != NeoMemberModifierKind.Static)
            {
                throw new System.InvalidOperationException(
                    $"Member '{member.id}' is not a static Class member.");
            }
            SchemaPlacement? placement = FindSchemaPlacement(member.id);
            if (placement is null)
            {
                if (ImplementsStaticInterfaceMember(member.id))
                    return null;
                throw new System.InvalidOperationException(
                    $"Static member '{member.id}' has no declaring Class.");
            }
            return ResolveCreatedValueMapKey(
                member,
                parentMapKey: null,
                parentId: placement.ownerClass.id);
        }

        private static string NormalizeStorageKey(string? declaration)
        {
            if (string.IsNullOrEmpty(declaration))
                return "inherit";
            if (declaration == "all")
            {
                throw new System.InvalidOperationException(
                    "Storage key 'all' is reserved for partition-scoped reads and cannot be declared on a member.");
            }
            return declaration!;
        }

        private static string? NormalizeMapKey(string? mapKey)
        {
            return string.IsNullOrEmpty(mapKey) || mapKey == "main"
                ? null
                : mapKey;
        }

        /// <summary>
        /// Resolves the independent storage anchor of a class-owned member.
        /// Unlike an instance field, a static declaration has no placement
        /// parent: explicit member storage wins, then the declaring class's
        /// inherited <c>allowedStorage</c>, and an unconstrained class defaults
        /// to Session.
        /// </summary>
        internal NeoValueOwnership ResolveStaticOwnership(Member member)
        {
            if (NeoExtensionRuntime.Descriptor(member) is not null)
                throw new System.InvalidOperationException($"Extension '{member.name}' cannot own a stored value.");
            if (member.Modifier != NeoMemberModifierKind.Static)
            {
                throw new System.InvalidOperationException(
                    $"Member '{member.id}' is not a static Class member.");
            }
            if (ConcreteDeclaredOwnership(member) is NeoValueOwnership declared)
            {
                return declared;
            }

            SchemaPlacement? placement = FindSchemaPlacement(member.id);
            if (placement is null)
            {
                if (ImplementsStaticInterfaceMember(member.id))
                    return NeoValueOwnership.Session;
                throw new System.InvalidOperationException(
                    $"Static member '{member.id}' has no declaring Class.");
            }
            if (TryResolveSchemaClassAllowedOwnership(
                    placement.ownerClass.id,
                    out NeoValueOwnership allowed))
            {
                return allowed;
            }
            return NeoValueOwnership.Session;
        }

        internal NeoValueOwnership ResolveStaticOwnership(string memberId)
        {
            if (!TryGetMember(memberId, out Member? member))
            {
                throw new System.ArgumentException(
                    $"No member exists for static binding '{memberId}'.",
                    nameof(memberId));
            }
            return ResolveStaticOwnership(member);
        }

        // A static binding's ownership is a property of the member, so the
        // dependency key is built once per member rather than per read.
        private readonly Dictionary<string, string> staticReadKeys = new(System.StringComparer.Ordinal);
        // Only getters and effects receive binding signals. Match the capture's
        // ordinal comparison to avoid retaining an inert subscription per entry.
        private readonly HashSet<string> staticSignals = new(System.StringComparer.Ordinal);
        private readonly Dictionary<string, NeoStaticBinding> staticBindings = new(System.StringComparer.Ordinal);

        /// <summary>Whether <paramref name="id"/> names an authored row, which outlives every store.</summary>
        internal bool IsAuthoredValue(string id) => data.values.ContainsKey(id);

        /// <summary>
        /// The authored row a copy of <paramref name="source"/> names, which a
        /// virtual row's derived id follows. A chain of copies names the first
        /// one, or the argument it copies. A row an expansion filled in is not
        /// authored, whether or not that expansion is installed yet.
        /// </summary>
        internal string? CopiedSourceId(MemberValue source)
        {
            if (replayDefaultGraph?.Arguments?.Contains(source.id) == true)
                return source.id;
            if (source.sourceValueId is { } first)
                return first;
            return IsAuthoredValue(source.id) ? source.id : null;
        }

        /// <summary>The one binding view of a static member; it resolves its target live.</summary>
        internal NeoStaticBinding StaticBinding(string memberId)
        {
            if (!staticBindings.TryGetValue(memberId, out NeoStaticBinding? binding))
                staticBindings[memberId] = binding = new NeoStaticBinding(this, memberId);
            return binding;
        }

        internal string StaticReadKey(string memberId, NeoValueOwnership ownership)
        {
            if (!staticReadKeys.TryGetValue(memberId, out string? key))
            {
                staticReadKeys[memberId] = key = $"static:{ownership}:{memberId}";
                staticSignals.Add(key);
            }
            return key;
        }

        /// <summary>
        /// Resolves a static member's active target. Missing overlay entries
        /// inherit <see cref="Member.valueId"/>; a present null entry is an
        /// explicit unset tombstone.
        /// </summary>
        internal bool TryResolveStaticBinding(
            string memberId,
            [NotNullWhen(true)] out Member? member,
            out NeoValueOwnership ownership,
            [NotNullWhen(true)] out string? valueId)
        {
            if (!TryGetMember(memberId, out member))
            {
                ownership = NeoValueOwnership.Asset;
                valueId = null;
                return false;
            }
            ownership = ResolveStaticOwnership(member);
            return TryResolveStaticBinding(member, ownership, out valueId);
        }

        /// <param name="ownership">The member's <see cref="ResolveStaticOwnership(Member)"/>.</param>
        internal bool TryResolveStaticBinding(
            Member member,
            NeoValueOwnership ownership,
            [NotNullWhen(true)] out string? valueId)
        {
            string readKey = StaticReadKey(member.id, ownership);
            NoteValueRead(readKey);
            // A rebind forgets every getter, so only an effect hears this key.
            if (instancesTracked)
                NoteRowRead(readKey);
            if (ownership == NeoValueOwnership.Asset)
            {
                valueId = member.valueId;
                return valueId is not null;
            }
            Dictionary<string, string?> bindings = GetWritableStore(ownership).staticBindings;
            if (candidateReadPlan is not null && candidateReadPlan.Bindings.TryGetValue((ownership, member.id), out var proposed))
            {
                valueId = proposed.present ? proposed.valueId : member.valueId;
                return valueId is not null;
            }
            if (bindings.TryGetValue(member.id, out string? overlaid))
            {
                valueId = overlaid;
                return valueId is not null;
            }
            valueId = member.valueId;
            return valueId is not null;
        }

        internal void SetStaticBinding(
            string memberId,
            NeoValueOwnership ownership,
            string? valueId)
        {
            if (!TryGetMember(memberId, out Member? member))
            {
                throw new System.ArgumentException(
                    $"No member exists for static binding '{memberId}'.",
                    nameof(memberId));
            }
            NeoValueOwnership resolvedOwnership = ResolveStaticOwnership(member);
            if (resolvedOwnership == NeoValueOwnership.Asset)
            {
                throw new System.InvalidOperationException(
                    $"Static member '{member.name}' is Immutable and cannot be rebound at runtime.");
            }
            if (ownership != resolvedOwnership)
            {
                throw new System.InvalidOperationException(
                    $"Static member '{member.name}' belongs to {resolvedOwnership} storage, not {ownership}.");
            }
            if (valueId is null && member.Requirement == NeoMemberRequirementKind.Required)
            {
                throw new System.ArgumentNullException(
                    nameof(valueId),
                    $"Required static member '{member.name}' cannot be cleared.");
            }

            ProjectSaveData store = GetWritableStore(ownership);
            bool hasCurrent;
            string? current;
            if (candidateReadPlan?.Bindings.TryGetValue((ownership, memberId), out var proposed) == true)
            {
                hasCurrent = proposed.present;
                current = proposed.valueId;
            }
            else
                hasCurrent = store.staticBindings.TryGetValue(memberId, out current);
            if (hasCurrent && current == valueId)
            {
                return;
            }
            var plan = new NeoWritePlan(this);
            plan.Bind(ownership, memberId, true, valueId);
            plan.Commit();
        }

        internal bool RestoreStaticBinding(
            string memberId,
            NeoValueOwnership ownership)
        {
            if (!TryGetMember(memberId, out Member? member))
            {
                throw new System.ArgumentException(
                    $"No member exists for static binding '{memberId}'.",
                    nameof(memberId));
            }
            NeoValueOwnership resolvedOwnership = ResolveStaticOwnership(member);
            if (resolvedOwnership == NeoValueOwnership.Asset)
            {
                return false;
            }
            if (ownership != resolvedOwnership)
            {
                throw new System.InvalidOperationException(
                    $"Static member '{member.name}' belongs to {resolvedOwnership} storage, not {ownership}.");
            }
            ProjectSaveData store = GetWritableStore(ownership);
            bool present = candidateReadPlan?.Bindings.TryGetValue((ownership, memberId), out var proposed) == true
                ? proposed.present : store.staticBindings.ContainsKey(memberId);
            if (!present)
                return false;
            var plan = new NeoWritePlan(this);
            plan.Bind(ownership, memberId, false, null);
            plan.Commit();
            return true;
        }

        private static void ValidateExportSchemaVersion(ProjectExportMetadata? metadata)
        {
            string? error = NeoProjectExportContract.GetSchemaVersionError(metadata);
            if (error is not null)
            {
                throw new System.InvalidOperationException(error);
            }
        }

        private static void ValidateInternalRecordRelations(ProjectData data)
        {
            if (data.internalRecordRelations is null)
            {
                throw new System.InvalidOperationException(
                    $"Project export schema version {NeoProjectExportContract.CurrentSchemaVersion} is missing the required 'internalRecordRelations' collection. Run `neo pull` and `neo export`.");
            }

            var edgeKeys = new HashSet<string>(System.StringComparer.Ordinal);
            foreach (var pair in data.internalRecordRelations)
            {
                InternalRecordRelation relation = pair.Value
                    ?? throw new System.InvalidOperationException(
                        $"Internal record relation '{pair.Key}' is null.");
                if (!string.Equals(pair.Key, relation.id, System.StringComparison.Ordinal))
                {
                    throw new System.InvalidOperationException(
                        $"Internal record relation dictionary key '{pair.Key}' does not match row id '{relation.id}'.");
                }
                if (relation.relationKind is not (InternalRecordRelationKinds.WorldGridTileImport
                    or InternalRecordRelationKinds.WorldGridObjectImport
                    or InternalRecordRelationKinds.WorldGridTileLayer
                    or InternalRecordRelationKinds.WorldGridObjectLayer
                    or InternalRecordRelationKinds.WorldTileCompatibleLayer
                    or InternalRecordRelationKinds.WorldTileDefaultLayer
                    or InternalRecordRelationKinds.WorldObjectCompatibleLayer
                    or InternalRecordRelationKinds.WorldObjectDefaultLayer
                    or InternalRecordRelationKinds.WorldTileLayerLinkTarget
                    or InternalRecordRelationKinds.WorldObjectLayerLinkTarget
                    or InternalRecordRelationKinds.WorldSmartTileNeighborTile))
                {
                    throw new System.InvalidOperationException(
                        $"Internal record relation '{relation.id}' uses unsupported relation kind '{relation.relationKind}'. Update the NeoCompose SDK.");
                }
                bool smartTileNeighbor = relation.relationKind
                    == InternalRecordRelationKinds.WorldSmartTileNeighborTile;
                string expectedSourceKind = smartTileNeighbor ? "value" : "class";
                if (!string.Equals(
                    relation.sourceRecordKind,
                    expectedSourceKind,
                    System.StringComparison.Ordinal))
                {
                    throw new System.InvalidOperationException(
                        $"World relation '{relation.id}' has unsupported source record kind '{relation.sourceRecordKind}'.");
                }
                if (!string.Equals(relation.targetRecordKind, "class", System.StringComparison.Ordinal))
                {
                    throw new System.InvalidOperationException(
                        $"World relation '{relation.id}' has unsupported target record kind '{relation.targetRecordKind}'.");
                }
                bool sourceExists = smartTileNeighbor
                    ? data.values.ContainsKey(relation.sourceRecordId)
                    : data.classes.ContainsKey(relation.sourceRecordId);
                if (!sourceExists)
                {
                    throw new System.InvalidOperationException(
                        $"Internal record relation '{relation.id}' references missing source {expectedSourceKind} '{relation.sourceRecordId}'.");
                }
                if (!data.classes.ContainsKey(relation.targetRecordId))
                {
                    throw new System.InvalidOperationException(
                        $"Internal record relation '{relation.id}' references missing target class '{relation.targetRecordId}'.");
                }
                bool ordered =
                    relation.relationKind == InternalRecordRelationKinds.WorldGridTileLayer
                    || relation.relationKind == InternalRecordRelationKinds.WorldGridObjectLayer;
                if (ordered && string.IsNullOrEmpty(relation.orderKey))
                {
                    throw new System.InvalidOperationException(
                        $"Ordered internal record relation '{relation.id}' is missing orderKey.");
                }
                if (!ordered && relation.orderKey is not null)
                {
                    throw new System.InvalidOperationException(
                        $"Unordered internal record relation '{relation.id}' must not define orderKey.");
                }
                string edgeKey = string.Join("\n", new[]
                {
                    relation.relationKind,
                    relation.sourceRecordKind,
                    relation.sourceRecordId,
                    relation.targetRecordKind,
                    relation.targetRecordId,
                });
                if (!edgeKeys.Add(edgeKey))
                {
                    throw new System.InvalidOperationException(
                        $"Internal record relation '{relation.id}' duplicates a live edge.");
                }
            }
        }

        private static void ValidateClassMemberPayload(ProjectData data)
        {
            if (data.classes is null)
            {
                throw new System.InvalidOperationException(
                    $"Project export is missing the required 'classes' collection. Run `neo pull` and `neo export`.");
            }
            if (data.members is null)
            {
                throw new System.InvalidOperationException(
                    $"Project export is missing the required 'members' collection. Run `neo pull` and `neo export`.");
            }
            if (data.values is null)
            {
                throw new System.InvalidOperationException(
                    $"Project export is missing the required 'values' collection. Run `neo pull` and `neo export`.");
            }
            foreach (var pair in data.members)
            {
                if (pair.Value is not DictionaryMember dictionary)
                    continue;
                string? error = NeoDictionaryMemberContract.GetValidationError(
                    dictionary.DeclaredKeyKind,
                    dictionary.keyEnumId,
                    dictionary.keyMemberId);
                if (error is null && dictionary.keyMemberId is string keyId
                    && (!data.members.TryGetValue(keyId, out Member? key) || keyId == pair.Key
                        || key.Requirement != NeoMemberRequirementKind.Required))
                    error = $"requires a non-nullable key member, found '{keyId}'.";
                if (error is not null)
                {
                    throw new System.InvalidOperationException(
                        $"Dictionary member '{pair.Key}' {error}");
                }
            }
        }

        /// <summary>
        /// The resolved class node for <paramref name="classId"/>, built on
        /// first use. Throws <see cref="CircularInheritanceError"/> on an
        /// inheritance cycle; nothing is cached then.
        /// </summary>
        internal NeoClassNode ResolveClassNode(string classId)
        {
            if (!classNodes.TryGetValue(classId, out NeoClassNode? node))
            {
                var chain = NeoSchemaClassInheritance.ResolveChain(
                    classId,
                    id => data.classes.TryGetValue(id, out var match)
                        ? match
                        : null);
                node = new NeoClassNode(this, classId, chain, data.members, ClassHooks(chain));
                classNodes.Add(classId, node);
            }
            return node;
        }

        internal IList<NeoSchemaClass> ResolveClassInheritanceChain(string classId) =>
            ResolveClassNode(classId).Chain;

        /// <summary>
        /// Whether <paramref name="expectedClassId"/> is on
        /// <paramref name="actualClassId"/>'s inheritance chain; false for an
        /// unknown or circular class.
        /// </summary>
        internal bool ClassChainContains(string actualClassId, string expectedClassId)
        {
            if (actualClassId == expectedClassId)
                return true;
            try
            {
                return ResolveClassNode(actualClassId).Extends(expectedClassId);
            }
            catch (CircularInheritanceError)
            {
                return false;
            }
        }

        /// <summary>
        /// Whether a row of <paramref name="classId"/> has
        /// <paramref name="slot"/>'s declared type by name: the declared class
        /// or a descendant, or an implementer of the declared interface. A
        /// constructed slot's arguments are judged by
        /// <see cref="NeoGenericResolution.ConstructedSlotAccepts"/>.
        /// </summary>
        internal bool SlotNamesClass(ClassMember slot, string classId) =>
            slot.DeclaredClassId is { } declaredClassId
                ? ClassChainContains(classId, declaredClassId)
                : InterfaceImplementers.Implements(classId, slot.DeclaredInterfaceId!);

        internal string StoredMemberPath(Member member) =>
            SchemaOwnerClassId(member.id) is string owner && TryGetClass(owner, out NeoSchemaClass? type)
                ? $"{type.name}.{member.name}" : member.name;

        internal string StoredRowPath(string id, Member? fallback = null)
        {
            var visiting = RentIdSet();
            try
            {
                return PathOf(id);
            }
            finally
            {
                ReturnIdSet(visiting);
            }

            string PathOf(string rowId)
            {
                TryInferMemberForValueId(rowId, out Member? member);
                if (member is not null && SchemaOwnerClassId(member.id) is not null)
                    return StoredMemberPath(member);
                if (visiting.Add(rowId))
                {
                    if (TryGetValue(rowId, out MemberValue? row) && EffectiveContainer(row) is { Length: > 0 } parentId
                        && TryGetValue(parentId, out MemberValue? parent)
                        && ChildPath(rowId, parentId, parent) is string stampedPath)
                        return stampedPath;
                    // Ordered collections can place their children through links without a
                    // containerId stamp. The same parent index serves member inference.
                    foreach (var parentEntry in InferMemberParents(rowId))
                        if (ChildPath(rowId, parentEntry.Key, parentEntry.Value) is string indexedPath)
                            return indexedPath;
                }
                return member is not null ? StoredMemberPath(member)
                    : fallback is not null ? StoredMemberPath(fallback) : rowId;
            }

            string? ChildPath(string childId, string parentId, MemberValue parent)
            {
                if (parent is ArrayMemberValue { value: { } entries })
                {
                    int index = System.Array.IndexOf(entries, childId);
                    if (index >= 0)
                        return $"{PathOf(parentId)}[{index}]";
                }
                else if (parent is ObjectMemberValue { value: { } entriesByKey })
                    foreach (var pair in entriesByKey)
                        if (pair.Value == childId)
                            return $"{PathOf(parentId)}[{pair.Key}]";
                return null;
            }
        }

        /// <summary>
        /// One stored-null rule for host and evaluator writes, including
        /// aggregate payloads. A type parameter position takes its binding's
        /// requirement from <paramref name="environment"/> or the slot's own
        /// (P127 §4.2); an unbound one refuses nothing.
        /// </summary>
        internal void RequireStoredValue(Member member, object? value, string? path = null, bool script = false, string? ownerClassName = null,
            string? pathContainerId = null, Member? pathContainerMember = null,
            IReadOnlyDictionary<string, NeoGenericEnvEntry>? environment = null)
        {
            object? scalar = value is NeoValueWritePayload { isValueReference: false } write ? write.value : value;
            if (scalar is not null and not (NeoValuePayload or NeoValueWritePayload or INeoValuePayloadProvider)
                && member is not (TupleMember or ListMember or DictionaryMember))
                return;
            path ??= StoredMemberPath(member);
            if (ownerClassName is not null)
                path = $"{ownerClassName}.{path}";
            Dictionary<string, MemberValue>? staged = null;
            HashSet<(string, string)>? visited = null;
            Check(member, value, path);

            void Check(Member slot, object? item, string location)
            {
                if (slot is GenericMember generic)
                {
                    IReadOnlyDictionary<string, NeoGenericEnvEntry>? bindings = environment ?? generic.ownerEnvironment;
                    if (bindings is null
                        || !bindings.TryGetValue(generic.genericParamId, out NeoGenericEnvEntry? binding)
                        || binding.memberId is not string boundId
                        || !TryGetMember(boundId, out Member? bound))
                        return;
                    slot = bound;
                }
                if (item is NeoValueWritePayload write)
                {
                    if (write.isValueReference)
                    {
                        CheckRow(slot, write.valueId!, location);
                        return;
                    }
                    item = write.value;
                }
                if (item is INeoValuePayloadProvider provider)
                    item = provider.ToNeoValuePayload();
                if (item is NeoValuePayload payload)
                {
                    // A box's reference positions are nullable by definition.
                    if (payload.valueType is not null)
                        return;
                    if (payload.valueRows.Count != 0)
                    {
                        staged ??= new Dictionary<string, MemberValue>();
                        foreach (MemberValue row in payload.valueRows)
                            staged[row.id] = row;
                    }
                    item = payload.value;
                }
                if (item is null)
                {
                    if (slot.Requirement != NeoMemberRequirementKind.Required)
                        return;
                    // Container positions can require a search. Resolve them only for a refusal.
                    if (pathContainerId is not null)
                        location = StoredRowPath(pathContainerId, pathContainerMember) + location;
                    else if (pathContainerMember is not null)
                        location = StoredMemberPath(pathContainerMember) + location;
                    int separator = location.IndexOf('.');
                    if (separator > 0 && TryGetClass(location.Substring(0, separator), out NeoSchemaClass? owner))
                        location = owner.name + location.Substring(separator);
                    string message = $"'{location}' is required and cannot store null.";
                    if (script || ActiveScriptContext is not null)
                        throw new NeoScript.NSGetterRuntimeError(message, NeoScript.NeoErrorContract.NeoInvalidOperationError);
                    throw new System.ArgumentNullException("value", message);
                }
                if (slot is TupleMember tuple)
                {
                    if (item is string[] ids)
                    {
                        for (int index = 0; index < ids.Length && index < tuple.elementMemberIds.Length; index++)
                            if (TryGetMember(tuple.elementMemberIds[index], out Member? element))
                                CheckRow(element, ids[index], $"{location}.Item{index + 1}");
                    }
                    else if (item is NeoScript.RuntimeTuple runtime)
                    {
                        for (int index = 0; index < runtime.Count; index++)
                            if (TryGetMember(tuple.elementMemberIds[index], out Member? element))
                                Check(element, runtime[index], $"{location}.Item{index + 1}");
                    }
                }
                else if (slot is ListMember list && TryGetMember(list.entryMemberId, out Member? entry))
                {
                    if (item is string[] ids)
                    {
                        for (int index = 0; index < ids.Length; index++)
                            CheckRow(entry, ids[index], $"{location}[{index}]");
                    }
                    else if (item is object?[] items)
                    {
                        for (int index = 0; index < items.Length; index++)
                            Check(entry, items[index], $"{location}[{index}]");
                    }
                }
                else if (slot is DictionaryMember map && TryGetMember(map.entryMemberId, out Member? mapEntry))
                {
                    Member? key = map.keyMemberId is string keyId && TryGetMember(keyId, out Member? declared) ? declared : null;
                    if (item is IDictionary<string, string> ids)
                    {
                        foreach (var pair in ids)
                        {
                            if (key is not null)
                                CheckRow(key, pair.Key, $"{location}.Key");
                            CheckRow(mapEntry, pair.Value, $"{location}[{pair.Key}]");
                        }
                    }
                    else if (item is System.Collections.IDictionary entries)
                    {
                        foreach (System.Collections.DictionaryEntry pair in entries)
                        {
                            if (key is not null)
                                Check(key, entries is NeoScript.RuntimeDictionary runtimeMap
                                    ? runtimeMap.RuntimeKey((string)pair.Key) : pair.Key, $"{location}.Key");
                            Check(mapEntry, pair.Value, $"{location}[{pair.Key}]");
                        }
                    }
                }
            }

            void CheckRow(Member slot, string id, string location)
            {
                if (!(visited ??= new HashSet<(string, string)>()).Add((slot.id, id)))
                    return;
                if ((staged is null || !staged.TryGetValue(id, out MemberValue? row)) && !TryGetValue(id, out row))
                    return;
                if (row.valueType is not null)
                    return;
                object? item = row switch
                {
                    NullMemberValue => null,
                    StringMemberValue text => text.value,
                    NumberMemberValue number => number.value,
                    BoolMemberValue flag => flag.value,
                    ArrayMemberValue array => array.value,
                    ObjectMemberValue map => map.value,
                    FileMemberValue file => file.value,
                    SpriteMemberValue sprite => sprite.value,
                    _ => row,
                };
                Check(slot, item, location);
            }
        }

        /// <summary>
        /// The row a host write puts in <paramref name="slot"/> must fit its
        /// arguments, read in <paramref name="environment"/>, the environment
        /// the slot was read in. An interface slot's row must be closed or
        /// determined by the interface and implement it with the slot's
        /// arguments (P113 §3.2 rule 1 and §3.3); a constructed class slot's
        /// must pass <see cref="NeoGenericResolution.ConstructedSlotAccepts"/>,
        /// refused in the server's words for an entry write. Every host write
        /// path into a slot runs this check before it imports the value;
        /// NeoScript writes check determination only, as the TypeScript
        /// runtime does.
        /// </summary>
        /// <remarks>
        /// The slot's label, <paramref name="ownerClassName"/>.<paramref name="key"/>
        /// or a bare <paramref name="key"/>, is built only for a refusal.
        /// </remarks>
        internal void RequireSlotAdmits(
            Member slot,
            string? ownerClassName,
            string key,
            NeoValueWritePayload? payload,
            IReadOnlyDictionary<string, NeoGenericEnvEntry> environment)
        {
            if (payload?.isValueReference != true)
                return;
            if (slot is not ClassMember classSlot)
                return;
            bool constructed = classSlot.DeclaredInterfaceId is null && classSlot.classArguments is { Count: > 0 };
            if (classSlot.DeclaredInterfaceId is null && !constructed)
                return;
            if (!TryGetValue(payload.valueId!, out ObjectMemberValue? row))
                return;
            if (NeoGeneratedTypesSupport.ResolveClassValueClassId(this, payload.valueId!, row) is not { } rowClassId)
                return;
            if (!constructed)
            {
                string? refusal = InterfaceImplementers.UnstampedRefusal(payload.valueId!, row, rowClassId, classSlot.DeclaredInterfaceId!)
                    ?? InterfaceImplementers.SlotRefusal(classSlot, ownerClassName, key, rowClassId, environment);
                if (refusal is not null)
                    throw new System.InvalidOperationException(refusal);
                return;
            }
            NeoSlotAdmission admission = NeoGenericResolution.ConstructedSlotAccepts(this, classSlot, rowClassId, environment);
            if (!admission.ok)
            {
                throw new System.InvalidOperationException(
                    $"Type \"{rowClassId}\" is not admissible in constructed slot \"{classSlot.name}\": {admission.reason}.");
            }
        }

        /// <summary>
        /// Why an <paramref name="interfaceId"/> slot can't hold
        /// <paramref name="valueId"/>'s row, or null when it can. The slot's
        /// label is built only for a refusal.
        /// </summary>
        internal string? InterfaceSlotRefusal(string interfaceId, string valueId, System.Func<string> slotLabel)
        {
            if (!TryGetValue(valueId, out ObjectMemberValue? row))
                return null;
            if (NeoGeneratedTypesSupport.ResolveClassValueClassId(this, valueId, row) is not { } rowClassId)
                return null;
            return InterfaceImplementers.RowRefusal(slotLabel, valueId, row, rowClassId, interfaceId);
        }

        /// <summary>
        /// P113 §1. The class arguments a row of <paramref name="rowClassId"/>
        /// takes: its <paramref name="stamp"/> first, as its runtime type,
        /// then <paramref name="slot"/>'s for each param the stamp leaves out.
        /// A variant slot's argument only bounds the row's: an
        /// <c>IProd&lt;out X&gt;</c> slot of <c>IProd&lt;Seed&gt;</c> holds a
        /// <c>VOne&lt;Sprout&gt;</c>.
        /// </summary>
        internal IReadOnlyDictionary<string, TypeBinding>? SlotClassArguments(
            ClassMember? slot,
            string rowClassId,
            IReadOnlyDictionary<string, TypeBinding>? stamp = null)
        {
            IReadOnlyDictionary<string, TypeBinding>? slotArguments = slot?.DeclaredInterfaceId is null
                ? slot?.classArguments
                : InterfaceImplementers.SlotClassArguments(slot, rowClassId);
            return NeoGenericResolution.CloseClassArgumentsFromStamp(this, stamp, slotArguments);
        }

        internal IList<MergedSchemaEntry> ResolveInstanceSurfaceSchema(string classId) =>
            ResolveClassNode(classId).Surface;

        /// <summary>
        /// Invalidates memoized inheritance/schema projections after an
        /// internal test or tooling seam mutates the otherwise read-mostly
        /// exported schema dictionaries in place.
        /// </summary>
        internal void InvalidateSchemaResolutionCaches()
        {
            // Getter watchers hear the dropped memo once every cache is reset.
            HoldGetterChanges();
            try
            {
                ResetSchemaResolutionCaches();
            }
            finally
            {
                ReleaseGetterChanges();
            }
        }

        private void ResetSchemaResolutionCaches()
        {
            // Function bodies, signatures, and terminal normalizers belong to the
            // current schema just like getter and dispatch metadata.
            lock (resolvedNSFunctionsLock)
            {
                resolvedNSFunctions.Clear();
                callableSignatures.Clear();
            }
            schemaOwnerClassIds = null;
            lock (authoredIndexes)
            {
                authoredIndexes.staticMembers = null;
                authoredIndexes.initializers = null;
            }
            authoredValueInferenceIndex = null;
            authoredClassOwnedRoots = null;
            InvalidateGetterMemo();
            InvalidateSharedEvaluationContext();
            worldKindsByClass.Clear();
            LayerLinkTargetByClass.Clear();
            ScriptSchemaPlacements.Clear();
            scriptSchemaPlacementsBuilt = false;
            ScriptCallableDispatch.Clear();
            ForgetSchemaResolutionSites();
            SchemaResolution = new object();
            variantRecipes.Clear();
            nextRecipe = 0;
            immutableCopies.Clear();
            Comparers = null;
            staticReadKeys.Clear();
            staticSignals.Clear();
            staticBindings.Clear();
            StaticBindingRevision++;
            foreach (NeoClassNode node in classNodes.Values)
                node.live = false;
            classNodes.Clear();
            interfaceImplementers = null;
            genericStaticOwnedRows = null;
            TypeRules.ForgetClassPairs();
            interfaceHooks.Clear();
            NeoGeneratedTypesSupport.InvalidateConstructorSchemaCaches(this);
            constantDeclarationValueIds.Clear();
            settledAggregateParameters.Clear();
            ApplyScriptRuntimeSchema();
        }

        private void NormalizeClassSchemas()
        {
            foreach (NeoSchemaClass schemaClass in data.classes.Values)
            {
                // Minimal legacy fixtures treat an omitted schema as empty.
                schemaClass.schema ??= new Dictionary<string, string>();
            }
        }

        /// <summary>
        /// An override that narrows its base's type can inherit a default it
        /// can't hold. It has no default then, and its class settles it.
        /// </summary>
        private void ClearInheritedDefaultsThatDoNotFit()
        {
            foreach (Member member in data.members.Values)
            {
                if (member.extendsMemberId is null || member.DeclaresDefaultValue)
                {
                    continue;
                }
                bool fits = member switch
                {
                    ClassMember { DeclaredClassId: { } slotClassId, defaultValue: { value: not null } } slot =>
                        ClassExtendsClass(slot.RowClassId(slot.defaultValue.classId), slotClassId),
                    GenericMember { defaultValue: { value: JObject } } => false,
                    _ => true,
                };
                if (!fits)
                {
                    member.ClearInheritedDefault();
                }
            }
        }

        /// <summary>
        /// A readonly (init-only) field stores like any other field,
        /// independent of storage, so only its placement is checked.
        /// </summary>
        private void ValidateReadOnlyMembers()
        {
            bool hasReadOnly = false;
            foreach (var member in data.members.Values)
                if (member.Mutability == NeoMemberMutabilityKind.ReadOnly)
                {
                    hasReadOnly = true;
                    break;
                }
            if (!hasReadOnly)
                return;

            var placed = new HashSet<string>();
            foreach (NeoSchemaClass schemaClass in data.classes.Values)
                placed.UnionWith(schemaClass.schema.Values);
            var interfaceStatics = new HashSet<string>();
            foreach (var schemaInterface in data.interfaces.Values)
                foreach (var slot in schemaInterface.members.Values)
                    if (slot.IsStatic && slot.implementationMemberId is string implementationId)
                        interfaceStatics.Add(implementationId);
            var entryTemplateIds = new HashSet<string>();
            foreach (Member candidate in data.members.Values)
            {
                switch (candidate)
                {
                    case TupleMember tuple:
                        entryTemplateIds.UnionWith(tuple.elementMemberIds);
                        break;
                    case ListMember list:
                        entryTemplateIds.Add(list.entryMemberId);
                        break;
                    case DictionaryMember dictionary:
                        entryTemplateIds.Add(dictionary.entryMemberId);
                        if (dictionary.keyMemberId is string keyId)
                            entryTemplateIds.Add(keyId);
                        break;
                }
            }

            foreach (Member declaration in data.members.Values)
            {
                if (declaration.Mutability != NeoMemberMutabilityKind.ReadOnly)
                    continue;
                string subject = $"Read-only member '{declaration.name}' ({declaration.id})";
                if (declaration.id == data.project.rootAssetsMemberId
                    || declaration.id == data.project.rootSaveFileMemberId
                    || declaration.id == data.project.rootSessionMemberId
                    || declaration.id == data.project.rootUserMemberId)
                {
                    throw new InvalidOperationException(
                        $"{subject} cannot be a project root.");
                }
                if (!placed.Contains(declaration.id)
                    && !(declaration.Modifier == NeoMemberModifierKind.Static && interfaceStatics.Contains(declaration.id)))
                {
                    throw new InvalidOperationException(
                        $"{subject} is not placed directly in a Class schema.");
                }
                if (entryTemplateIds.Contains(declaration.id))
                {
                    throw new InvalidOperationException(
                        $"{subject} cannot be a collection entry template.");
                }
                if (ResolveDeclaredStorage(declaration) == NeoMemberStorage.Writable)
                {
                    throw new InvalidOperationException(
                        $"{subject} cannot declare Writable storage; Writable members are written at runtime.");
                }
                if (!IsReadOnlyValueBearing(declaration))
                {
                    throw new InvalidOperationException(
                        $"{subject} must be value-bearing.");
                }
            }

            ValidateReadOnlyAbstractContracts();
        }

        private void ValidateReadOnlyAbstractContracts()
        {
            var contracts = new NeoSchemaClassInheritance.AbstractContractLookup(
                id => data.members.TryGetValue(id, out Member? value) ? value : null);
            foreach (Member member in data.members.Values)
            {
                Member? abstractContract = contracts.Find(member);
                if (abstractContract is null)
                    continue;

                if (abstractContract.Mutability == NeoMemberMutabilityKind.ReadOnly
                    && member.Mutability != NeoMemberMutabilityKind.ReadOnly)
                {
                    throw new InvalidOperationException(
                        $"Member '{member.name}' ({member.id}) cannot implement abstract read-only member '{abstractContract.name}' ({abstractContract.id}) with a non-read-only, instance-backed override.");
                }

                if (member.Mutability == NeoMemberMutabilityKind.ReadOnly
                    && abstractContract.Mutability != NeoMemberMutabilityKind.ReadOnly
                    && !IsGetterOnlyAbstractContract(abstractContract))
                {
                    throw new InvalidOperationException(
                        $"Read-only member '{member.name}' ({member.id}) cannot implement setter-required abstract member '{abstractContract.name}' ({abstractContract.id}).");
                }
            }

            var interfaceDispatch = NeoInterfaceDispatch.ForSchemaValidation(this);
            foreach (NeoSchemaClass schemaClass in data.classes.Values)
            {
                IList<MergedSchemaEntry> surface =
                    ResolveInstanceSurfaceSchema(schemaClass.id);
                if (!schemaClass.IsAbstract)
                {
                    foreach (MergedSchemaEntry entry in surface)
                    {
                        if (!data.members.TryGetValue(entry.memberId, out Member? member)
                            || member.Modifier != NeoMemberModifierKind.Abstract
                            || member.Mutability != NeoMemberMutabilityKind.ReadOnly)
                        {
                            continue;
                        }
                        throw new InvalidOperationException(
                            $"Concrete Class '{schemaClass.name}' ({schemaClass.id}) does not implement abstract read-only member '{member.name}' ({member.id}). Add a concrete read-only override.");
                    }
                }

                ValidateReadOnlyInterfaceSetters(schemaClass, surface, interfaceDispatch);
            }
        }

        private bool IsGetterOnlyAbstractContract(Member member)
        {
            if (ResolveDeclaredStorage(member) == NeoMemberStorage.Immutable)
            {
                return true;
            }
            return member is NSPropertyMember property
                && property.setterCode is null
                && property.setter is null;
        }

        private void ValidateReadOnlyInterfaceSetters(
            NeoSchemaClass schemaClass,
            IList<MergedSchemaEntry> surface,
            NeoInterfaceDispatch dispatch)
        {
            var readOnlyKeys = new Dictionary<string, Member>();
            var readOnlySites = new Dictionary<(string, string), Member>();
            foreach (MergedSchemaEntry entry in surface)
            {
                if (data.members.TryGetValue(entry.memberId, out Member? member)
                    && member.Mutability == NeoMemberMutabilityKind.ReadOnly)
                {
                    readOnlyKeys[entry.schemaKey] = member;
                    if (member.explicitImplementation is { } site)
                        readOnlySites.TryAdd((site.interfaceId, site.interfaceMemberId), member);
                }
            }
            if (readOnlyKeys.Count == 0)
                return;

            var receiver = TypeBindings.OpenClass(schemaClass.id, schemaClass.genericParams);
            foreach (var construction in dispatch.Closure(receiver))
            {
                var contract = data.interfaces[construction.Head!.InterfaceId!];
                foreach (var pair in contract.members)
                {
                    if (pair.Value.kind != NeoInterfaceMemberKind.Property || pair.Value.IsStatic
                        || !pair.Value.IsSettable || pair.Value.SetterAccess == NeoMemberAccessKind.Private)
                        continue;
                    string slot = pair.Value.id ?? pair.Key;
                    Member? member = readOnlyKeys.GetValueOrDefault(pair.Key)
                        ?? readOnlySites.GetValueOrDefault((contract.id, slot));
                    if (member is null)
                        continue;
                    Member setter;
                    try
                    {
                        setter = data.members[dispatch.Resolve(receiver, construction, slot, "set").MemberId];
                    }
                    catch (NeoScript.NSGetterRuntimeError error)
                    {
                        throw new InvalidOperationException(
                            $"Class '{schemaClass.name}' cannot fulfill settable interface property '{pair.Key}' from Interface '{contract.name}' ({contract.id}): {error.Message}", error);
                    }
                    if (setter.Mutability != NeoMemberMutabilityKind.ReadOnly)
                        continue;
                    throw new InvalidOperationException(
                        $"Read-only member '{setter.name}' ({setter.id}) on Class '{schemaClass.name}' cannot fulfill settable interface property '{pair.Key}' from Interface '{contract.name}' ({contract.id}).");
                }
            }
        }

        private NeoMemberStorage ResolveDeclaredStorage(Member member)
            => DeclaredStorage(member);

        private static bool IsReadOnlyValueBearing(Member member) =>
            member is not NSPropertyMember
            && member is not FunctionMember
            && member is not NSFunctionMember;


        /// <summary>
        /// Guard + adoption for partition-stamped rows found in the main
        /// values map at construction (spec §6). <see cref="ProjectData"/> is
        /// shared across clients (one <c>NeoProjectStore</c> schema, many
        /// saves), so a sibling client's <see cref="LoadValuePartition"/>
        /// legitimately leaves a partition's stamped rows merged in. Those are
        /// adopted as already loaded — re-loading them would double-load. A
        /// stamped row that no loaded partition holds is rejected loudly: main
        /// rows are never stamped.
        /// </summary>
        private void AdoptStampedMainValueRows()
        {
            foreach (var pair in data.values)
            {
                string? mapKey = pair.Value?.mapKey;
                if (string.IsNullOrEmpty(mapKey))
                    continue;
                if (!PartitionShipsRow(mapKey!, pair.Key, out NeoLoadedValuePartition? partition))
                {
                    throw new System.InvalidOperationException(
                        $"Value '{pair.Key}' in the main partition is stamped with partition '{mapKey}', but no loaded partition '{mapKey}' holds it. Partition rows must ship in their partition; run `neo pull` and `neo export`.");
                }
                loadedPartitionRowIds[mapKey!] = partition.RowIds;
            }
        }

        /// <summary>Reads only the partition cache, never a partition file.</summary>
        private bool PartitionShipsRow(
            string mapKey,
            string rowId,
            [NotNullWhen(true)] out NeoLoadedValuePartition? partition)
        {
            return data.valuePartitions.TryGetLoaded(mapKey, out partition)
                && partition.RowIds.Contains(rowId);
        }

        internal bool TryGetValueOwnership(string id, out NeoValueOwnership ownership)
        {
            NeoValueNode? node = null;
            return TryGetValueOwnership(id, ref node, out ownership);
        }

        /// <summary>
        /// <see cref="TryGetValueOwnership(string, out NeoValueOwnership)"/>
        /// through a node the caller keeps, so the row read that follows
        /// reuses the one id lookup.
        /// </summary>
        internal bool TryGetValueOwnership(string id, ref NeoValueNode? node, out NeoValueOwnership ownership)
        {
            if (TryGetReplayDefaultRow(id, out _))
            {
                ownership = NeoValueOwnership.Session;
                return true;
            }

            if (candidateReadPlan is not null)
                return candidateReadPlan.TryGetOwnership(id, out ownership);
            return TryGetCommittedOwnership(id, ref node, out ownership);
        }

        private bool TryGetAuthoredOwnership(string id, NeoValueNode? node, out NeoValueOwnership ownership)
        {
            if (node is null)
                return authoredOwnership.TryGetValue(id, out ownership);
            if (node.authoredOwnershipEpoch != authoredOwnershipEpoch)
            {
                node.hasAuthoredOwnership = authoredOwnership.TryGetValue(id, out node.authoredOwnership);
                node.authoredOwnershipEpoch = authoredOwnershipEpoch;
            }
            ownership = node.authoredOwnership;
            return node.hasAuthoredOwnership;
        }

        internal bool TryGetCommittedOwnership(string id, out NeoValueOwnership ownership)
        {
            NeoValueNode? node = null;
            return TryGetCommittedOwnership(id, ref node, out ownership);
        }

        private bool TryGetCommittedOwnership(string id, ref NeoValueNode? node, out NeoValueOwnership ownership)
        {
            if (candidateReplay?.Allocations.ContainsKey(id) == true)
            {
                ownership = NeoValueOwnership.Session;
                return true;
            }

            if (node is not { live: true })
                node = ValueNode(id);
            if (node?.session is not null)
            {
                ownership = NeoValueOwnership.Session;
                return true;
            }
            if (node?.save is not null)
            {
                ownership = NeoValueOwnership.Save;
                return true;
            }
            if (node?.user is not null)
            {
                ownership = NeoValueOwnership.User;
                return true;
            }
            // Reachable from a writable root but not yet shadowed (sparse): still
            // writable in that store.
            if (TryGetAuthoredOwnership(id, node, out ownership))
            {
                return true;
            }
            if (node?.Asset(data) is not null)
            {
                ownership = NeoValueOwnership.Asset;
                return true;
            }
            if (TryResolveVirtualOwnership(id, out ownership))
            {
                return true;
            }
            ownership = NeoValueOwnership.Asset;
            return false;
        }

        internal bool HasWritableValue(
            NeoValueOwnership ownership,
            string valueId)
        {
            if (ownership == NeoValueOwnership.Session && candidateReplay?.Allocations.ContainsKey(valueId) == true)
                return true;
            if (candidateReadPlan?.Rows.TryGetValue((ownership, valueId), out MemberValue? proposed) == true)
                return proposed is not null;

            if (ownership == NeoValueOwnership.Asset)
                return false;
            return GetWritableStore(ownership).values.ContainsKey(valueId);
        }

        /// <summary>
        /// Test/seed helper: shadow a save value at its stable id. Value ids are
        /// stable instance identities, so seeding a value is just a write at its
        /// own id; <paramref name="memberId"/> is retained for call-site
        /// readability but no longer maps through an override table.
        /// </summary>
        internal void AddSaveValue<TMemberValue>(string memberId, TMemberValue value) where TMemberValue : MemberValue
        {
            _ = memberId;
            SetWritableValue(NeoValueOwnership.Save, value);
        }

        internal void SetSaveValue<TMemberValue>(TMemberValue value) where TMemberValue : MemberValue
        {
            SetWritableValue(NeoValueOwnership.Save, value);
        }

        internal void SetSaveValueSilently<TMemberValue>(TMemberValue value) where TMemberValue : MemberValue
        {
            SetWritableValueSilently(NeoValueOwnership.Save, value);
        }

        /// <summary>
        /// Stable-id overlay resolution for a writable (Save/Session) node: the
        /// selected ownership store's row when present, then the authored
        /// default. Save and Session are independent overlays; neither falls
        /// through to the other. A removal tombstone
        /// (<see cref="MemberValue.IsRemoved"/>) resolves as <b>unset</b>
        /// (returns false, never falling through) — otherwise the authored asset
        /// default. This is the shadow rule <c>save.values[id] ?? authored</c>
        /// shared with the web overlay, and is what lets a save stay sparse:
        /// untouched values read through to the defaults by their stable id.
        /// </summary>
        internal bool TryGetOverlaidValue<TValue>(
            NeoValueOwnership ownership, string id,
            [NotNullWhen(true)] out TValue? value) where TValue : MemberValue
        {
            TryGetOverlaidValue(ownership, id, out MemberValue? row);
            value = row as TValue;
            return value is not null;
        }

        // Implemented on MemberValue for the reason TryGetValue is.
        internal bool TryGetOverlaidValue(
            NeoValueOwnership ownership, string id,
            [NotNullWhen(true)] out MemberValue? value)
        {
            if (TryGetReplayDefaultRow(id, out value))
                return true;
            if (ReplayAllocation(id) is MemberValue allocated)
            {
                value = allocated;
                return true;
            }

            if (candidateReadPlan is null)
                return TryGetCommittedOverlaidValue(ownership, id, out value);
            NoteValueRead(id);
            value = candidateReadPlan.Resolve(ownership, id);
            return value is not null;
        }

        internal bool TryGetCommittedOverlaidValue<TValue>(
            NeoValueOwnership ownership,
            string id,
            [NotNullWhen(true)] out TValue? value) where TValue : MemberValue
        {
            TryGetCommittedOverlaidValue(ownership, id, out MemberValue? row);
            value = row as TValue;
            return value is not null;
        }

        internal bool TryGetCommittedOverlaidValue(
            NeoValueOwnership ownership,
            string id,
            [NotNullWhen(true)] out MemberValue? value)
        {
            NeoValueNode? node = null;
            value = ReadCommittedOverlay(ownership, id, ref node);
            return value is not null;
        }

        /// <summary>
        /// <see cref="TryGetOverlaidValue(NeoValueOwnership, string, out MemberValue)"/>
        /// through a node the caller keeps, as <see cref="ReadValue(NeoValueOwnership, string, ref NeoValueNode)"/>
        /// does for owned reads.
        /// </summary>
        internal MemberValue? ReadOverlaidValue(NeoValueOwnership ownership, string id, ref NeoValueNode? node)
        {
            if (replayDefaultGraph != null && TryGetReplayDefaultRow(id, out MemberValue? staged))
                return staged;
            if (ReadsCandidate)
            {
                TryGetOverlaidValue(ownership, id, out MemberValue? overlaid);
                return overlaid;
            }
            return ReadCommittedOverlay(ownership, id, ref node);
        }

        private MemberValue? ReadCommittedOverlay(NeoValueOwnership ownership, string id, ref NeoValueNode? node)
        {
            NoteValueRead(id, node);
            // A physical row wins over every lower layer, including a tombstone
            // that masks them. A member keeps the answer until its next change.
            if (node is not { live: true })
            {
                if (departedReads == DepartedReads.None && ownership != NeoValueOwnership.Asset
                    && GetWritableStore(ownership).values.TryGetValue(id, out var row) && row is not null)
                    return row.IsRemoved ? null : row;
                node = ValueNode(id);
            }
            MemberValue? writable = StoredRow(node, ownership);
            if (writable is not null)
                return writable.IsRemoved ? null : writable;
            return node?.Asset(data) ?? CommittedVirtualRow(id, node);
        }

        /// <summary>
        /// Resolves the row a writable mutation should clone. Session writes
        /// may shadow an existing Save row, while ordinary Session member
        /// reads remain independent from Save via
        /// <see cref="TryGetOverlaidValue{TValue}"/>.
        /// </summary>
        internal bool TryGetWritableShadowSource<TValue>(
            NeoValueOwnership ownership,
            string id,
            [NotNullWhen(true)] out TValue? value) where TValue : MemberValue
        {
            if (candidateReplay?.Allocations.TryGetValue(id, out MemberValue? allocated) == true)
            {
                value = allocated as TValue;
                return value is not null;
            }

            NoteValueRead(id);
            value = null;
            if (ownership != NeoValueOwnership.Asset)
            {
                var store = GetWritableStore(ownership);
                if (store.values.TryGetValue(id, out var ownedRow))
                {
                    if (ownedRow.IsRemoved)
                        return false;
                    value = ownedRow as TValue;
                    return value is not null;
                }
            }
            if (ownership == NeoValueOwnership.Session
                && saveData.values.TryGetValue(id, out var saveRow))
            {
                if (saveRow.IsRemoved)
                    return false;
                value = saveRow as TValue;
                return value is not null;
            }
            if (data.values.TryGetValue(id, out var authoredRow))
            {
                value = authoredRow as TValue;
                return value is not null;
            }
            if (TryResolveVirtualValue(id, out var virtualRow))
            {
                value = virtualRow as TValue;
                return value is not null;
            }
            return false;
        }

        /// <summary>
        /// Returns a writable clone of <paramref name="row"/> keeping its id, so a
        /// writable <c>Set</c> can mutate + shadow it without touching the shared
        /// authored asset object it may have resolved through.
        /// </summary>
        /// <param name="sharesArrayEntries">The caller replaces an array row's entries rather than editing them,
        /// so the clone reads the committed array instead of copying it.</param>
        internal MemberValue CloneRowForWrite(MemberValue row, bool sharesArrayEntries = false) =>
            CloneValueRow(row, sharesArrayEntries);

        /// <summary>
        /// Ensures the value at <paramref name="id"/> is present in the
        /// <paramref name="ownership"/> store as a writable shadow — cloning
        /// the resolved (authored or already-owned) row at the <b>same</b>
        /// id when nothing is shadowed yet. No-op when already shadowed.
        /// This is the row-level clone-on-write primitive: because ids are
        /// stable, shadowing the single mutated row is sufficient (its
        /// parent already references this id). Returns false when there is
        /// no row to shadow.
        /// </summary>
        internal bool EnsureWritableShadow(NeoValueOwnership ownership, string id)
        {
            if (ownership == NeoValueOwnership.Asset)
                return false;
            var store = GetWritableStore(ownership);
            if (store.values.ContainsKey(id))
                return true;
            if (!TryGetOverlaidValue(ownership, id, out MemberValue? resolved))
                return false;
            SetWritableValueSilently(ownership, CloneValueRow(resolved));
            return true;
        }

        /// <summary>
        /// Writes a minimal removal <b>tombstone</b>
        /// (<see cref="NeoValueMarks.Removed"/>) at <paramref name="id"/> so
        /// resolution returns <b>unset</b> instead of falling through to the
        /// authored default. This is sparse explicit removal — only the single
        /// tombstone row is shadowed; the parent record is untouched. (Contrast
        /// <see cref="RemoveWritableShadow"/>, which drops the shadow so the
        /// authored default resurfaces.) The marker carries no payload or child
        /// references, so the replaced value's owned descendants become
        /// collectable — see <see cref="WriteRemovalTombstone"/> for the hard-remove
        /// variant that reclaims them.
        /// </summary>
        internal void WriteTombstone(NeoValueOwnership ownership, string id)
        {
            if (ownership == NeoValueOwnership.Asset)
            {
                throw new System.InvalidOperationException(
                    "Cannot tombstone an asset-owned value.");
            }
            NeoTimestamp nowIso = NeoTimestamp.Now();
            // Minimal marker — no payload, no child links. Resolution only checks
            // `mark`, so the stored value is genuinely null and the removed value's
            // children are no longer referenced through it.
            var tombstone = new NullMemberValue
            {
                id = id,
                createdAt = nowIso,
                updatedAt = nowIso,
                mark = NeoValueMarks.Removed,
            };
            SetWritableValue(ownership, tombstone, "mark");
        }

        /// <summary>
        /// Hard-removes the value at <paramref name="id"/>: stamps a minimal
        /// removal <see cref="WriteTombstone">tombstone</see> in its place and
        /// reclaims the replaced value's now-orphaned descendants from the writable
        /// store (mirroring the collection <c>Remove</c> ops' GC). Descendants
        /// still referenced elsewhere are preserved by the reachability check, and
        /// authored-only rows are never touched.
        /// </summary>
        internal void WriteRemovalTombstone(NeoValueOwnership ownership, string id)
        {
            var formerChildren = new List<(string valueId, Member? member)>();
            if (TryGetOverlaidValue(ownership, id, out MemberValue? replaced))
            {
                Member? sourceMember = TryInferMemberForValueId(
                    id,
                    out Member? inferredMember)
                        ? inferredMember
                        : null;
                formerChildren.AddRange(EnumerateOwnedChildLinks(replaced, sourceMember));
                if (sourceMember is ListMember list && IsUnorderedList(list))
                {
                    Member? entryMember = TryResolveCollectionEntryMember(sourceMember);
                    if (entryMember is not null)
                    {
                        foreach (string memberId in EnumerateContainerMemberValueIds(ownership, id))
                        {
                            formerChildren.Add((memberId, entryMember));
                        }
                    }
                }
            }
            var plan = new NeoWritePlan(this);
            NeoTimestamp now = NeoTimestamp.Now();
            plan.Set(ownership, new NullMemberValue
            {
                id = id,
                createdAt = now,
                updatedAt = now,
                mark = NeoValueMarks.Removed
            }, "mark");
            StageVirtualFootprintRemoval(plan, ownership, id);
            var reachableByOwnership = new Dictionary<NeoValueOwnership, HashSet<string>>();
            var visitedByOwnership = new Dictionary<NeoValueOwnership, HashSet<string>>();
            using (ReadCandidate(plan))
            {
                foreach (var child in formerChildren)
                {
                    NeoValueOwnership childOwnership =
                        ChildOwnership(child.member, ownership);
                    if (childOwnership == NeoValueOwnership.Asset)
                        continue;
                    if (!reachableByOwnership.TryGetValue(childOwnership, out var reachable))
                    {
                        reachable = BuildReachableWritableValueIds(childOwnership);
                        reachableByOwnership[childOwnership] = reachable;
                        visitedByOwnership[childOwnership] = new HashSet<string>();
                    }
                    StageOwnedRemoval(plan, childOwnership, child.valueId, child.member, false,
                        visitedByOwnership[childOwnership], reachable);
                }
            }
            plan.Commit();
        }

        /// <summary>
        /// Drops the writable shadow at <paramref name="id"/> so resolution
        /// falls back through the overlay to the authored default. Notifies
        /// bound nodes so they refresh. Returns true when a shadow was
        /// removed.
        /// </summary>
        internal bool RemoveWritableShadow(NeoValueOwnership ownership, string id)
        {
            if (ownership == NeoValueOwnership.Asset || !HasWritableValue(ownership, id))
                return false;
            var plan = new NeoWritePlan(this);
            plan.Remove(ownership, id);
            plan.Commit();
            return true;
        }

        internal void SetWritableValue<TMemberValue>(
            NeoValueOwnership ownership,
            TMemberValue value,
            string? changedField = null) where TMemberValue : MemberValue
        {
            var plan = new NeoWritePlan(this);
            plan.Set(ownership, value, changedField);
            plan.Commit();
        }

        internal void SetWritableValues(NeoValueOwnership ownership, IReadOnlyList<MemberValue> values)
        {
            var plan = new NeoWritePlan(this);
            foreach (MemberValue value in values)
                plan.Set(ownership, value);
            plan.Commit();
        }

        internal void SetWritableValueSilently<TMemberValue>(
            NeoValueOwnership ownership,
            TMemberValue value) where TMemberValue : MemberValue
        {
            var plan = new NeoWritePlan(this);
            plan.Set(ownership, value, silent: true);
            plan.Commit();
        }

        /// <summary>
        /// Publishes C#'s writes to the culture or number format
        /// <paramref name="row"/> holds (P127 §12.1). C# changes the CLR
        /// object in place, so a changed one is written the way a vector field
        /// write is: marked dirty, and notified. Returns the published row, or
        /// null when nothing changed. Deferred reads/saves keep the stored
        /// payload if retained NativeDigits has an invalid length. Only an
        /// explicit store encodes strictly.
        /// </summary>
        internal PayloadMemberValue? PublishHeldPayloadWrite(NeoValueOwnership ownership, PayloadMemberValue row)
        {
            if (HeldPayloadWrite(row) is not { } next)
                return null;
            SetWritableValue(ownership, next, "value");
            return next;
        }

        /// <summary>Publishes C#'s writes to every culture or number format <paramref name="ownership"/>'s store holds.</summary>
        internal void PublishHeldPayloadWrites(NeoValueOwnership ownership)
        {
            List<PayloadMemberValue>? changed = null;
            foreach (MemberValue row in GetWritableStore(ownership).values.Values)
            {
                if (row is PayloadMemberValue held && HeldPayloadWrite(held) is { } next)
                    (changed ??= new()).Add(next);
            }
            if (changed is null)
                return;
            var plan = new NeoWritePlan(this);
            foreach (PayloadMemberValue next in changed)
                plan.Set(ownership, next, "value");
            plan.Commit();
        }

        private PayloadMemberValue? HeldPayloadWrite(PayloadMemberValue row)
        {
            if (row.live is not { } held)
                return null;
            JObject? current = NeoStorablePayloads.TryEncode(held);
            if (current is null || JToken.DeepEquals(row.storedValue, current))
                return null;
            var next = (PayloadMemberValue)CloneValueRow(row);
            next.value = current;
            next.updatedAt = NeoTimestamp.Now();
            next.mark = null;
            NeoGeneratedTypesSupport.RememberBox(next, held);
            return next;
        }

        /// <param name="node">The live node of <paramref name="value"/>'s id, when the caller holds it.</param>
        private void StoreWritableValue(NeoValueOwnership ownership, MemberValue value, NeoValueNode? node = null, bool fresh = false)
        {
            ThrowIfUserWrite(ownership);
            GetWritableStore(ownership).values[value.id] = value;
            IndexStoreWrite(ownership, value, node, fresh: fresh);
        }

        /// <param name="node">The live node of <paramref name="valueId"/>, when the caller holds it.</param>
        private void NotifyWritableValueChanged(
            NeoValueOwnership ownership, string valueId, string? changedField = null, bool valueChanged = true,
            bool membershipChanged = true, NeoWritePlan? plan = null, NeoValueNode? node = null)
        {
            if (valueChanged)
                PublishWritableValueChange(ownership, valueId, plan, node);
            else
                foreach (NeoMember member in IndexedNodes(valueId))
                    if (!member.isDisposed && member.ownership == ownership)
                        member.RefreshCommittedValue();
            if (membershipChanged)
                NotifyContainerMembershipChanged(ownership, valueId, plan);
            if (ownership == PersistedOwnership)
                RaiseSaveValueChanged(valueId, changedField);
        }

        /// <summary>
        /// Publishes one constructor graph after its complete row set has been
        /// collision-, ownership-, shape-, and partition-validated. Every id
        /// is fresh, so ordinary overlay stamping and replacement-index checks
        /// are redundant. Rows become visible as one graph before callbacks
        /// run; subscribers therefore cannot observe a partially published
        /// constructor result.
        /// </summary>
        internal void PublishConstructedSessionRows(
            List<MemberValue> values, bool trackGetterConstruction = true)
        {
            if (trackGetterConstruction)
                NoteGetterConstruction(values);
            if (nestedConstructorCapture is not null)
                foreach (MemberValue row in values)
                    for (var scope = nestedConstructorCapture; scope is not null; scope = scope.Parent)
                        scope.Allocations.Add(row.id);
            if (candidateReplay is not null)
            {
                foreach (MemberValue row in values)
                {
                    if (candidateReplay.Allocations.ContainsKey(row.id))
                        throw new InvalidOperationException($"Duplicate constructor allocation '{row.id}'.");
                    candidateReplay.SetAllocation(row.id, row);
                }
                return;
            }

            foreach (MemberValue value in values)
            {
                sessionData.values.Add(value.id, value);
                SyncValueNode(value.id);
                RecordReplayAllocation(value.id);
                IndexConstructedParent(value);
                if (value is ObjectMemberValue)
                    IndexLookupBindingRow(NeoValueOwnership.Session, value.id, value);
                if (!string.IsNullOrEmpty(value.containerId))
                {
                    AddMembership(
                        sessionEntriesByContainer,
                        sessionContainerByRow,
                        value.id,
                        value.containerId!);
                }
            }
            // A P75 replay publishes a throwaway graph it reclaims before
            // returning. Announcing ids no subscriber has ever seen — and will
            // never see again — is pure churn on every live tick.
            if (isReplayingVirtualInstance)
                return;
            // Each id is new to the Session store (Add above rejects a
            // duplicate), so no Session subscriber or recorded read set names
            // it yet. Only a cached evaluation row could, and that refreshes.
            foreach (MemberValue value in values)
            {
                RefreshSharedEvaluationRow(
                    NeoValueOwnership.Session,
                    value.id);
                if (!string.IsNullOrEmpty(value.containerId))
                {
                    RaiseContainerChanged(
                        NeoValueOwnership.Session,
                        value.containerId!);
                }
            }
        }

        private void TouchWritableStoreUpdatedAt(NeoValueOwnership ownership)
        {
            if (ownership == PersistedOwnership)
            {
                PersistedData.updatedAt = NeoTimestamp.Now();
            }
        }

        internal void SetSavePayloadRows(object? payload)
        {
            if (payload is not NeoValuePayload wrapped)
                return;
            foreach (var row in wrapped.valueRows)
            {
                SetSaveValue(row);
            }
        }

        internal void SetWritablePayloadRows(NeoValueOwnership ownership, object? payload)
        {
            var plan = new NeoWritePlan(this);
            StageWritablePayloadRows(plan, ownership, payload);
            plan.Commit();
        }

        internal void StageWritablePayloadRows(NeoWritePlan plan, NeoValueOwnership ownership, object? payload)
        {
            if (payload is not NeoValuePayload wrapped)
                return;
            foreach (MemberValue row in wrapped.valueRows)
                plan.Set(ownership, row);
        }

        // Import/adoption establishes ownership first. Partition stamps describe
        // placement, so a detached graph inherits its new slot's partition.
        internal void RestampAdoptedValue(NeoWritePlan plan, NeoValueOwnership ownership,
            string valueId, Member member, MemberValue parent,
            NeoScript.NeoScriptAllocationTracker? allocations = null)
        {
            string? mapKey = AdoptedMapKey(member, parent);
            // Assignment can adopt a fresh constructor graph just as a constructor
            // argument can. Its descendants already have their inherited stamps.
            if (ownership == NeoValueOwnership.Session && allocations is not null
                && plan.TryGetWritable(ownership, valueId, out var root)
                && allocations.IsKnownNormalizedParentlessGraph(valueId, root, mapKey, null))
                return;
            RestampAdoptedGraph(plan, ownership, valueId, member, mapKey);
        }

        internal string? AdoptedMapKey(Member member, MemberValue parent) =>
            ResolveCreatedValueMapKey(member, parent.mapKey, parent.id);

        /// <summary>
        /// Stamps an adopted graph with its slot's partition. Moving an object
        /// the save already holds stages its root alone: the commit stamps the
        /// rows it owns without copying them (<see cref="PrepareAdoptedPartitions"/>).
        /// </summary>
        internal void RestampAdoptedGraph(NeoWritePlan plan, NeoValueOwnership ownership,
            string valueId, Member member, string? mapKey, string? containerId = null)
        {
            var stamps = new Dictionary<string, MemberValue>(System.StringComparer.Ordinal);
            // A script's held batch commits such a move at once, which it
            // can't while another plan is committing.
            if (ownership == PersistedOwnership && (plan.HeldBy is null || commitsUnderScriptBatch == 0)
                && PersistedData.values.TryGetValue(valueId, out MemberValue? saved) && !saved.IsRemoved)
            {
                StageAdoptedPartition(plan, ownership, valueId, mapKey, stamps, containerId);
                // Within one partition, what the object owns is stamped already,
                // unless this plan has staged stamps for an earlier move.
                if (saved.mapKey != mapKey || plan.StagedMoveStamps)
                    plan.MoveSaved(ownership, valueId, member);
            }
            else
            {
                CollectAdoptedPartitions(plan, ownership, valueId, member, mapKey, new(System.StringComparer.Ordinal), stamps, containerId);
                // An object that only the project or this plan holds can own saved ones.
                if (ownership == PersistedOwnership && !plan.StagedMoveStamps)
                    foreach (string id in stamps.Keys)
                        if (plan.StagedMoveStamps = HoldsSaved(id))
                            break;
            }
            StageStamps(plan, ownership, stamps);
        }

        // Staging invalidates the plan's containment index. Delay it until
        // traversal finishes so multiple unordered lists share one index.
        private static void StageStamps(NeoWritePlan plan, NeoValueOwnership ownership, Dictionary<string, MemberValue> stamps)
        {
            foreach (MemberValue stamped in stamps.Values)
                plan.Set(ownership, stamped, explicitPartition: true);
        }

        /// <summary>
        /// Stages stamps alone. One says where a row is stored and is no part
        /// of its value, so only a write already pending is announced.
        /// </summary>
        private static void StageSilentStamps(NeoWritePlan plan, NeoValueOwnership ownership, Dictionary<string, MemberValue> stamps)
        {
            foreach (MemberValue stamped in stamps.Values)
            {
                var key = (ownership, stamped.id);
                plan.Set(ownership, stamped, plan.ChangedField(key),
                    silent: !plan.Rows.ContainsKey(key) || plan.IsSilent(key), explicitPartition: true);
            }
        }

        /// <summary>The row as stamped, or null when it has none.</summary>
        private MemberValue? StageAdoptedPartition(NeoWritePlan plan, NeoValueOwnership ownership,
            string valueId, string? mapKey, Dictionary<string, MemberValue> stamps, string? containerId)
        {
            // Sparse schema defaults have no row to move. Do not materialize them.
            MemberValue? row = plan.Resolve(ownership, valueId);
            if (row is null)
                return null;
            // A replayed constructor's stored argument already sits in its own list.
            if (containerId is not null && !string.IsNullOrEmpty(row.containerId) && row.containerId != containerId
                && !IsReferenceOwnedByReplayingVirtualInstance(ownership, valueId))
                throw new InvalidOperationException($"Value '{valueId}' already belongs to unordered list '{row.containerId}', expected '{containerId}'.");
            if (row.mapKey == mapKey && (containerId is null || row.containerId == containerId))
            {
                stamps.Remove(valueId);
                return row;
            }
            MemberValue stamped = CloneRowForWrite(row);
            stamped.mapKey = mapKey;
            if (containerId is not null)
                stamped.containerId = containerId;
            stamps[valueId] = stamped;
            return stamped;
        }

        /// <summary>Whether the save holds a committed row at <paramref name="id"/>.</summary>
        internal bool HoldsSaved(string id) =>
            PersistedData.values.TryGetValue(id, out MemberValue? row) && !row.IsRemoved;

        // Captures that a worker may still be serializing. They share the
        // save's rows, so a row can't change in place while one is open.
        private int openSaveCaptures;

        /// <summary>
        /// Finds the partition of every row below the saved objects
        /// <paramref name="plan"/> moves. Rows that can't be stamped where they
        /// are join the plan as copies; <see cref="StampAdoptedPartitions"/>
        /// stamps the rest once the plan installs.
        /// </summary>
        private void PrepareAdoptedPartitions(NeoWritePlan plan)
        {
            if (plan.HasSavedMoves)
                plan.AdoptedPartitions = WalkSavedMoves(plan, inPlace: true);
        }

        /// <summary>Stages every stamp the plan's moves need, so that a copy it makes next reads them.</summary>
        private void StageAdoptedPartitions(NeoWritePlan plan)
        {
            if (!plan.HasSavedMoves)
                return;
            WalkSavedMoves(plan, inPlace: false);
            plan.ForgetSavedMoves();
        }

        private Dictionary<string, string?> WalkSavedMoves(NeoWritePlan plan, bool inPlace)
        {
            var visited = new Dictionary<string, string?>(System.StringComparer.Ordinal);
            // By row: an object can be reached before the one that owns it,
            // whose later stamp is the one that counts.
            var stamps = new Dictionary<string, MemberValue>(System.StringComparer.Ordinal);
            var sessionStamps = new Dictionary<string, MemberValue>(System.StringComparer.Ordinal);
            foreach (var pair in plan.Rows)
                if (pair.Value is not null && plan.Options(pair.Key).MovedAs is { } member && !visited.ContainsKey(pair.Key.id))
                    CollectAdoptedPartitions(plan, pair.Key.ownership, pair.Key.id, member, pair.Value.mapKey, visited, stamps,
                        inPlace: inPlace, sessionStamps: sessionStamps);
            StageSilentStamps(plan, PersistedOwnership, stamps);
            StageSilentStamps(plan, NeoValueOwnership.Session, sessionStamps);
            return visited;
        }

        /// <summary>
        /// Whether a stamp can go on the stored row itself. A pending row takes
        /// it in the plan, and the save needs a copy when only the project
        /// holds the row or an open capture shares it.
        /// </summary>
        private bool StampsInPlace(NeoWritePlan plan, NeoValueOwnership ownership, string valueId)
        {
            if (plan.Rows.ContainsKey((ownership, valueId)))
                return false;
            if (ownership == PersistedOwnership && PersistedData.values.ContainsKey(valueId))
                return System.Threading.Volatile.Read(ref openSaveCaptures) == 0;
            return ownership == NeoValueOwnership.Session && sessionData.values.ContainsKey(valueId)
                || rowIndex.TryGetValue(valueId, out var slot) && slot.row is not null;
        }

        /// <summary>Stamps the rows the installed plan's moves carried, wherever each is stored.</summary>
        private void StampAdoptedPartitions(Dictionary<string, string?> partitions)
        {
            var synchronizer = suppressLiveAutoCommit ? null : loader as NeoSaveSynchronizer;
            foreach (var (id, mapKey) in partitions)
            {
                if (rowIndex.TryGetValue(id, out var slot) && slot.row is { } constructed)
                    constructed.mapKey = mapKey;
                if (sessionData.values.TryGetValue(id, out MemberValue? session))
                    session.mapKey = mapKey;
                if (PersistedData.values.TryGetValue(id, out MemberValue? saved) && saved.mapKey != mapKey)
                {
                    saved.mapKey = mapKey;
                    synchronizer?.MarkDirtyValue(id, null);
                }
            }
            foreach (var (id, mapKey) in partitions)
                if (virtualValueIdsByRoot.ContainsKey(id) || nestedReplayRootsByOwner.ContainsKey(id))
                    RestampExpansion(id, id, new Dictionary<string, string?> { [id] = mapKey });
        }

        /// <param name="sessionStamps">
        /// Stamps of what a saved row holds only for this session, which moves
        /// with it. Null for a graph being adopted whole.
        /// </param>
        private void CollectAdoptedPartitions(NeoWritePlan plan, NeoValueOwnership ownership,
            string valueId, Member member, string? mapKey, Dictionary<string, string?> visited,
            Dictionary<string, MemberValue> stamps, string? containerId = null, bool inPlace = false,
            Dictionary<string, MemberValue>? sessionStamps = null)
        {
            // An object can be reached again below one that moved after it.
            if (visited.TryGetValue(valueId, out string? stampedKey) && stampedKey == mapKey)
                return;
            visited[valueId] = mapKey;
            var ownStamps = ownership == NeoValueOwnership.Session && sessionStamps is not null ? sessionStamps : stamps;
            MemberValue? row = inPlace && StampsInPlace(plan, ownership, valueId)
                ? plan.Resolve(ownership, valueId)
                : StageAdoptedPartition(plan, ownership, valueId, mapKey, ownStamps, containerId);
            if (row is null)
                return;
            foreach (var child in EnumerateOwnedChildLinks(row, member))
            {
                if (child.member is null)
                    continue;
                bool session = sessionStamps is not null && ChildOwnership(child.member, ownership) == NeoValueOwnership.Session
                    && plan.TryGetWritable(NeoValueOwnership.Session, child.valueId, out _);
                if (session || AdoptsPartitionChild(plan, ownership, child.valueId, child.member))
                    CollectAdoptedPartitions(plan, session ? NeoValueOwnership.Session : ownership, child.valueId, child.member,
                        ResolveCreatedValueMapKey(child.member, mapKey, valueId), visited, stamps, inPlace: inPlace, sessionStamps: sessionStamps);
            }
            if (member is ListMember list && IsUnorderedList(list)
                && TryResolveCollectionEntryMember(list, row) is Member entry
                && ChildOwnership(entry, ownership) != NeoValueOwnership.Asset)
            {
                var entries = new HashSet<string>(EnumerateContainerMemberValueIds(ownership, valueId));
                entries.UnionWith(plan.ContainerCandidates(valueId));
                foreach (string id in entries)
                    if (AdoptsPartitionChild(plan, ownership, id, entry) && plan.Resolve(ownership, id)?.containerId == valueId)
                        CollectAdoptedPartitions(plan, ownership, id, entry,
                            ResolveCreatedValueMapKey(entry, mapKey, valueId), visited, stamps, inPlace: inPlace, sessionStamps: sessionStamps);
            }
            // Writes over a sparse instance's construction have no stored link.
            if (!virtualValueIdsByRoot.ContainsKey(valueId) && !nestedReplayRootsByOwner.ContainsKey(valueId)
                || WrittenVirtualOverlays(plan, ownership, ownership, valueId) is not { } overlays)
                return;
            var known = new Dictionary<string, string?> { [valueId] = mapKey };
            foreach (var overlay in overlays)
                CollectAdoptedPartitions(plan, ownership, overlay.valueId, overlay.member,
                    OverlayMapKey(overlay, valueId, known), visited, stamps, inPlace: inPlace, sessionStamps: sessionStamps);
        }

        private bool AdoptsPartitionChild(NeoWritePlan plan, NeoValueOwnership ownership, string valueId, Member member)
        {
            NeoValueOwnership declared = ChildOwnership(member, ownership);
            if (declared == NeoValueOwnership.Asset)
                return false;
            if (declared == ownership)
                return true;
            // Fresh clones are wholly Session-backed before adoption, including
            // fields declared Save/User. Do not follow a lower-layer source row.
            return ownership == NeoValueOwnership.Session
                && plan.TryGetWritable(ownership, valueId, out _)
                && !plan.TryGetWritable(declared, valueId, out _)
                && !data.values.ContainsKey(valueId);
        }

        internal string ImportValueReference(
            NeoValueOwnership targetOwnership,
            string sourceValueId,
            string? currentDestinationValueId = null,
            ListenerCopyIntent listenerCopyIntent = ListenerCopyIntent.IndependentCopy,
            Dictionary<string, string>? clonedValueIds = null)
        {
            return ImportValueReference(
                targetOwnership,
                sourceValueId,
                out _,
                currentDestinationValueId, listenerCopyIntent, clonedValueIds);
        }

        /// <param name="movedValueIds">The rows the import moved rather than copied; null when it copied.</param>
        internal string ImportValueReference(
            NeoValueOwnership targetOwnership,
            string sourceValueId,
            out HashSet<string>? movedValueIds,
            string? currentDestinationValueId = null,
            ListenerCopyIntent listenerCopyIntent = ListenerCopyIntent.IndependentCopy,
            Dictionary<string, string>? clonedValueIds = null)
        {
            if (EnclosingWritePlan is { } candidate)
            {
                var checkpoint = candidate.Open();
                try
                {
                    string imported = ImportValueReference(candidate, targetOwnership, sourceValueId, out movedValueIds, currentDestinationValueId, listenerCopyIntent, clonedValueIds);
                    candidate.Close();
                    return imported;
                }
                catch
                {
                    candidate.Rollback(checkpoint);
                    throw;
                }
            }
            var plan = new NeoWritePlan(this);
            string result = ImportValueReference(plan, targetOwnership, sourceValueId, out movedValueIds, currentDestinationValueId, listenerCopyIntent, clonedValueIds);
            plan.Commit();
            return result;
        }

        internal string ImportValueReference(
            NeoWritePlan plan,
            NeoValueOwnership targetOwnership,
            string sourceValueId,
            out bool sourceMoved,
            string? currentDestinationValueId = null,
            ListenerCopyIntent listenerCopyIntent = ListenerCopyIntent.IndependentCopy,
            Dictionary<string, string>? clonedValueIds = null,
            (string? parentId, string? key) requestedSlot = default)
        {
            string result = ImportValueReference(plan, targetOwnership, sourceValueId, out HashSet<string>? moved, currentDestinationValueId, listenerCopyIntent, clonedValueIds, requestedSlot: requestedSlot);
            sourceMoved = moved is not null;
            return result;
        }

        /// <inheritdoc cref="ImportValueReference(NeoValueOwnership, string, out HashSet{string}, string, ListenerCopyIntent)"/>
        internal string ImportValueReference(
            NeoWritePlan plan,
            NeoValueOwnership targetOwnership,
            string sourceValueId,
            out HashSet<string>? movedValueIds,
            string? currentDestinationValueId = null,
            ListenerCopyIntent listenerCopyIntent = ListenerCopyIntent.IndependentCopy,
            Dictionary<string, string>? clonedValueIds = null,
            string? destinationParentId = null,
            (string? parentId, string? key) requestedSlot = default,
            string? destinationMemberId = null,
            (Member member, MemberValue parent)? unorderedSlot = null)
        {
            string? slotClassId = SlotSuppliedClassId(plan, sourceValueId);
            string imported = ImportValueReferenceGraph(
                plan,
                targetOwnership,
                sourceValueId,
                out movedValueIds,
                currentDestinationValueId,
                listenerCopyIntent,
                clonedValueIds,
                destinationParentId, requestedSlot, destinationMemberId, unorderedSlot);
            if (slotClassId is not null)
                NameCopiedRootClass(plan, targetOwnership, imported, slotClassId);
            return imported;
        }

        /// <summary>
        /// P113 §4.2. The class a row takes from its class slot when it names
        /// none. Null when the row names its class.
        /// </summary>
        private string? SlotSuppliedClassId(NeoWritePlan plan, string valueId)
        {
            if (plan.Resolve(valueId) is not ObjectMemberValue { classId: null })
                return null;
            return TryInferMemberForValueId(valueId, out Member? slot)
                && slot is ClassMember classSlot
                    ? classSlot.DeclaredClassId
                    : null;
        }

        /// <summary>
        /// P113 §4.2. A copy leaves the slot that supplied its root's class,
        /// so the copied root names it: an interface slot has no class to
        /// fall back to.
        /// </summary>
        private void NameCopiedRootClass(NeoWritePlan plan, NeoValueOwnership ownership, string rootId, string classId)
        {
            if (!plan.Rows.TryGetValue((ownership, rootId), out MemberValue? root))
                return;
            if (root is not ObjectMemberValue { classId: null })
                return;
            MemberValue named = CloneValueRow(root);
            named.classId = classId;
            plan.Set(ownership, named, silent: true);
        }

        /// <summary>
        /// Whether a static initializer's plan takes a child from a parent no root
        /// reaches. Only an initializer's temporary is such a parent: a run-time
        /// assignment of a temporary's member still refuses.
        /// </summary>
        private bool InitializesStaticFromTemporary(NeoWritePlan plan, string parentValueId, NeoValueOwnership parentOwnership) =>
            staticInitializationPlans.Count != 0
            && ReferenceEquals(staticInitializationPlans.Peek(), plan)
            && CanProveUnreachable(parentOwnership, new[] { parentValueId });

        /// <summary>
        /// Stores the rows of a default that left the expansion it came from.
        /// Its new owner isn't in that expansion, so a reload finds only
        /// stored rows there.
        /// </summary>
        private void StoreAdoptedDefaults(NeoWritePlan plan, NeoValueOwnership ownership, string rootId, Member? rootMember, string? ownerId)
        {
            if (!TryCommittedPlacement(rootId, out VirtualClassPlacement placement) || placement.rootId == rootId
                || placement.schemaKey is null && placement.parentValueId == ownerId)
                return;
            var graph = new Dictionary<string, Member?>(System.StringComparer.Ordinal);
            CollectOwnedGraph(ownership, rootId, rootMember ?? placement.member, graph);
            foreach (string id in graph.Keys)
            {
                if (PlanRow(plan, ownership, id) is not { } row)
                    continue;
                MemberValue stored = CloneValueRow(row);
                if (stored is ObjectMemberValue { value: { } fields } && TryResolveVirtualClassChildren(id, out var defaults))
                    foreach (var link in defaults)
                        fields.TryAdd(link.Key, link.Value);
                plan.Set(ownership, stored, silent: true);
            }
        }

        private string ImportValueReferenceGraph(
            NeoWritePlan plan,
            NeoValueOwnership targetOwnership,
            string sourceValueId,
            out HashSet<string>? movedValueIds,
            string? currentDestinationValueId,
            ListenerCopyIntent listenerCopyIntent,
            Dictionary<string, string>? clonedValueIds,
            string? destinationParentId = null,
            (string? parentId, string? key) requestedSlot = default,
            string? destinationMemberId = null,
            (Member member, MemberValue parent)? unorderedSlot = null)
        {
            if (targetOwnership == NeoValueOwnership.Asset)
            {
                throw new System.InvalidOperationException("Cannot import a writable value into asset ownership.");
            }
            movedValueIds = null;
            if (!plan.TryGetOwnership(sourceValueId, out NeoValueOwnership sourceOwnership))
            {
                return sourceValueId;
            }
            if (sourceOwnership == NeoValueOwnership.Session
                && ExistingValueNode(sourceValueId)?.sharedGetterResult == true)
            {
                TryInferMemberForValueId(sourceValueId, out Member? sharedMember);
                return PrepareFreshClone(plan, targetOwnership, sourceOwnership, sourceValueId, sharedMember, listenerCopyIntent, clonedValueIds);
            }
            if (sourceOwnership == targetOwnership)
            {
                // Reassigning a slot to the exact row it already owns is a
                // harmless no-op. Every other same-store assignment must
                // adopt a parentless row; otherwise two owned edges would
                // silently form a DAG.
                if (currentDestinationValueId == sourceValueId)
                {
                    return sourceValueId;
                }
                // The contract that types a root no slot holds, which the next line drops.
                Member? rootMember = ExistingValueNode(sourceValueId)?.retainedRoot?.member;
                ForgetRetainedRoot(plan, sourceValueId);
                if (TryFindOwnedParent(targetOwnership, sourceValueId, out string? parentValueId, out NeoValueOwnership parentOwnership))
                {
                    // A shared getter result is copied. So is a temporary's member in a
                    // static initializer: a parent no root reaches there is the
                    // temporary (P127 §1.2).
                    if ((sourceOwnership == NeoValueOwnership.Session && HasSharedGetterAncestor(parentValueId))
                        || InitializesStaticFromTemporary(plan, parentValueId, parentOwnership))
                    {
                        TryInferMemberForValueId(sourceValueId, out Member? sharedChildMember);
                        return PrepareFreshClone(plan, targetOwnership, sourceOwnership, sourceValueId, sharedChildMember, listenerCopyIntent, clonedValueIds);
                    }
                    if (IsPlacedValue(parentOwnership, parentValueId))
                    {
                        string? destination = null;
                        if ((requestedSlot.parentId ?? destinationParentId) is { } parentId)
                            destination = SlotName(parentId, currentDestinationValueId, requestedSlot.key);
                        else if (destinationMemberId is not null)
                            destination = DeclaredSlotName(destinationMemberId);
                        else if (currentDestinationValueId is not null)
                            destination = RowPath(currentDestinationValueId, new());
                        throw new System.InvalidOperationException(OwnershipError(sourceValueId, parentValueId, destination));
                    }
                    // P127 §8.1. An unplaced graph's slot only refers to its value,
                    // so the new slot takes the same row and the graph keeps it.
                    bool placed = IsPlacedDestination(targetOwnership, destinationParentId);
                    if (placed)
                        AssertPlaceableGraph(plan, sourceOwnership, sourceValueId, currentDestinationValueId, rootMember);
                    ShareValue(sourceValueId);
                    // The row's new slot is its placed owner.
                    if (placed)
                        NotePlacedOwner(plan, sourceOwnership, sourceValueId, destinationParentId);
                    return sourceValueId;
                }
                // Placing a graph checks what it shares; only sharing gives a
                // row a second owner. A graph the host holds is placed but
                // parentless, and can still share a row a placed slot owns.
                if (sharedValueIds.Count != 0 && IsPlacedDestination(targetOwnership, destinationParentId))
                {
                    AssertPlaceableGraph(plan, sourceOwnership, sourceValueId, currentDestinationValueId, rootMember);
                    NotePlacedOwner(plan, sourceOwnership, sourceValueId, destinationParentId);
                }
                CaptureListenerMove(plan, sourceOwnership, targetOwnership, sourceValueId, null);
                StoreAdoptedDefaults(plan, sourceOwnership, sourceValueId, rootMember, requestedSlot.parentId ?? destinationParentId);
                // P114 §3. Adopting writes only the new parent, so a getter whose
                // owner climb ended at this row must hear it, and in a held batch
                // the climb's next read of the row must see the parent first.
                if (plan.HeldBy is { } batch)
                    batch.Touch(sourceValueId);
                else
                    InvalidateGetterMemoForRow(sourceValueId);
                return sourceValueId;
            }
            // Its defaults belong to the store that holds it, so they come
            // before a replay's temporary copy at the same id.
            if (currentDestinationValueId == sourceValueId)
                EnsureVirtualReplayArgumentReady(sourceValueId);
            Member? sourceMember = TryInferMemberForValueId(
                sourceValueId,
                out Member? inferredSourceMember)
                    ? inferredSourceMember
                    : null;
            // A cross-store import keeps the source's ids only for a value
            // nothing else owns. Keeping them for a value the destination
            // graph already owns would attach that row twice. Keeping them
            // for a value another parent owns would shadow the parent's row
            // for unscoped readers, so a write through the new slot would
            // rewrite the parent's value. Either way the new owner takes a
            // fresh-id copy, unless the slot already holds this row.
            bool checkedPlacement = plan.CheckedSessionMove is { } check && check.id == sourceValueId && check.revision == WriteRevision;
            bool unplacedOwner = false;
            if (!checkedPlacement && currentDestinationValueId != sourceValueId
                && (TryFindOwnedParent(targetOwnership, sourceValueId, out _)
                    || TryFindOwnedParent(sourceOwnership, sourceValueId, out string? ownerId, out NeoValueOwnership ownerOwnership)
                        && !(unplacedOwner = targetOwnership == PersistedOwnership
                            && !IsPlacedValue(ownerOwnership, ownerId)
                            && !HasSharedGetterAncestor(ownerId)
                            && !InitializesStaticFromTemporary(plan, ownerId, ownerOwnership))))
            {
                return PrepareFreshClone(plan,
                    targetOwnership,
                    sourceOwnership,
                    sourceValueId,
                    sourceMember, listenerCopyIntent, clonedValueIds);
            }
            if (sourceOwnership == NeoValueOwnership.Session && targetOwnership == PersistedOwnership)
            {
                // An entry a pending collection released is unreachable, which
                // the committed rows can't show yet.
                bool released = scriptWriteBatch?.TryGetEntryParent(sourceOwnership, sourceValueId, out _) == true;
                if (!checkedPlacement && !released && !unplacedOwner
                    && !CanProveUnreachable(NeoValueOwnership.Session, new[] { sourceValueId })
                    && BuildReachableWritableValueIds(NeoValueOwnership.Session).Contains(sourceValueId))
                {
                    return CloneValueGraphToOwnership(
                        plan,
                        targetOwnership,
                        sourceValueId,
                        new Dictionary<string, string>(),
                        sourceMember);
                }
                // A parentless Session graph is normally moved into Save with
                // stable ids so live aliases can be retargeted. If any owned
                // row id already participates in the Save graph, moving would
                // overwrite that row and silently give it two parents. Clone
                // the complete source graph with fresh ids instead.
                bool collides = !checkedPlacement && OwnedValueGraphCollidesWithOwnership(
                        sourceOwnership,
                        targetOwnership,
                        sourceValueId,
                        sourceMember,
                        new HashSet<string>());
                if (collides)
                {
                    return PrepareFreshClone(plan,
                        targetOwnership,
                        sourceOwnership,
                        sourceValueId,
                        sourceMember, listenerCopyIntent, clonedValueIds);
                }
                ForgetRetainedRoot(plan, sourceValueId);
                if (!checkedPlacement)
                    AssertPlaceableGraph(plan, sourceOwnership, sourceValueId, currentDestinationValueId, sourceMember);
                // P127 §8.1. The unplaced graph keeps referring to the row it held.
                if (unplacedOwner)
                {
                    ShareValue(sourceValueId, sourceMember);
                    NotePlacedOwner(plan, targetOwnership, sourceValueId, destinationParentId);
                }
                CaptureListenerMove(plan, sourceOwnership, targetOwnership, sourceValueId, sourceMember);
                // When the destination is already known, apply its partition and
                // containment stamps to the promoted copies in the same walk.
                string? containerId = null;
                string? mapKey = null;
                if (checkedPlacement && unorderedSlot is { } slot)
                {
                    containerId = slot.parent.id;
                    mapKey = AdoptedMapKey(slot.member, slot.parent);
                    sourceMember = slot.member;
                }
                movedValueIds = new HashSet<string>(System.StringComparer.Ordinal);
                int localRows = checkedPlacement && containerId is not null && candidateReadPlan is null
                    && candidateReplay is null && scriptWriteBatch is null && plan.HeldBy is null ? 0 : -1;
                PromoteValueGraph(
                    plan,
                    NeoValueOwnership.Session,
                    targetOwnership,
                    sourceValueId,
                    movedValueIds, ref localRows,
                    sourceMember, checkedPlacement ? sourceValueId : null, containerId, mapKey);
                plan.HeldBy?.MoveAttachments(movedValueIds, NeoValueOwnership.Session, targetOwnership);
                if (checkedPlacement)
                {
                    plan.PromotedRows = movedValueIds;
                    if (localRows > 0 && plan.Rows.Count == localRows * 2)
                        plan.DetachedMoveVersion = plan.Version;
                }
                return sourceValueId;
            }
            var copies = new Dictionary<string, string>();
            string copy = CloneValueGraphToOwnership(plan, targetOwnership, sourceValueId, copies, sourceMember);
            // Only a removed entry has changed owners. A copy whose original
            // is still owned must leave its locals pointing at the original.
            if (sourceOwnership == PersistedOwnership && targetOwnership == NeoValueOwnership.Session
                && plan.HeldBy is { HasReleases: true } releasingBatch
                && releasingBatch.TryGetEntryParent(sourceOwnership, sourceValueId, out var parent) && parent is null)
                movedValueIds = new HashSet<string>(copies.Keys, System.StringComparer.Ordinal);
            return copy;
        }

        /// <summary>
        /// Creates a fresh-id copy of an authoritative owned graph for a new
        /// parent in another writable store. Reference edges such as Lookup
        /// selections retain their target ids; only schema-owned rows clone.
        /// </summary>
        internal string CloneOwnedValueReferenceForNewParent(
            NeoValueOwnership targetOwnership,
            NeoValueOwnership sourceOwnership,
            string sourceValueId,
            Member? sourceMember,
            Dictionary<string, string>? clonedValueIds = null)
        {
            if (targetOwnership == NeoValueOwnership.Asset)
            {
                throw new System.InvalidOperationException(
                    "Cannot clone an owned value graph into asset ownership.");
            }
            return CloneOwnedValueGraphWithFreshIdsAtomic(
                targetOwnership,
                sourceOwnership,
                sourceValueId,
                sourceMember,
                ListenerCopyIntent.ConstructionProjection, clonedValueIds);
        }

        /// <summary>
        /// Assigns a Class value to a static record's stamped leaf. The
        /// record's value map is authored data, so the imported graph's root
        /// replaces the leaf at its own id in the writable store, keeping
        /// the leaf's identity fields.
        /// </summary>
        /// <param name="movedValueIds">The rows the import moved to another store rather than copied; null when it didn't.</param>
        internal NeoShadowImport StageShadowImport(
            NeoWritePlan plan,
            NeoValueOwnership ownership,
            string sourceValueId,
            MemberValue existing,
            Member member,
            out HashSet<string>? movedValueIds,
            System.Action? beforeReplacement = null)
        {
            bool hasSourceOwnership = plan.TryGetOwnership(sourceValueId, out NeoValueOwnership sourceOwnership);
            string importedValueId = ImportValueReference(
                plan,
                ownership,
                sourceValueId,
                out movedValueIds,
                existing.id);
            if (importedValueId == existing.id)
                return NeoShadowImport.Unchanged;
            if (plan.Resolve(ownership, importedValueId) is not { } imported)
            {
                throw new System.InvalidOperationException(
                    $"Imported Class value '{importedValueId}' has no {ownership} row to shadow '{existing.id}' with.");
            }
            beforeReplacement?.Invoke();
            MemberValue shadow = CloneValueRow(imported);
            shadow.id = existing.id;
            shadow.sourceValueId = existing.sourceValueId;
            shadow.mapKey = existing.mapKey;
            shadow.containerId = existing.containerId;
            shadow.createdAt = existing.createdAt;
            if (hasSourceOwnership && (movedValueIds is not null || importedValueId == sourceValueId))
                Random.PreserveInstanceOnMove(plan, sourceOwnership, sourceValueId, ownership, existing.id);
            CaptureShadowListenerRename(plan, ownership, importedValueId, shadow);
            plan.Remove(ownership, importedValueId);
            StageInPlaceReplacement(plan, ownership, shadow, member);
            return movedValueIds is not null || importedValueId == sourceValueId
                ? NeoShadowImport.Moved
                : NeoShadowImport.Copied;
        }

        /// <summary>
        /// Creates a complete, parentless copy of an owned Class value graph
        /// in Session storage. Unlike sparse overlay import, every owned row
        /// receives a fresh id. Lookup selections remain references.
        /// </summary>
        internal string CloneValueReference(
            string sourceValueId,
            NeoValueOwnership? sourceOwnership = null,
            Member? sourceMember = null) =>
            CloneValueReference(sourceValueId, sourceOwnership, sourceMember, null, out _)!;

        internal string? CloneValueReference(string sourceValueId, NeoValueOwnership? sourceOwnership,
            Member? sourceMember, NeoScript.NeoScriptAllocationTracker? tracker, out NeoScript.NeoScriptObject? local)
        {
            local = null;
            ObjectMemberValue? sourceRow;
            bool foundSource = sourceOwnership is NeoValueOwnership exactOwnership
                ? TryGetValue(exactOwnership, sourceValueId, out sourceRow)
                : TryGetValue(sourceValueId, out sourceRow);
            if (string.IsNullOrEmpty(sourceValueId) || !foundSource || sourceRow is null)
            {
                throw new System.InvalidOperationException(
                    $"Cannot clone Class value '{sourceValueId}': its object value row does not exist.");
            }

            sourceMember ??= TryInferMemberForValueId(sourceValueId, out Member? inferred)
                ? inferred
                : null;
            string? sourceClassId = sourceRow.classId
                ?? (sourceMember as ClassMember)?.DeclaredClassId;
            if (!string.IsNullOrEmpty(sourceClassId)
                && TryResolveSchemaClassAllowedOwnership(sourceClassId!, out var allowedOwnership)
                && allowedOwnership == NeoValueOwnership.Asset)
            {
                throw new System.InvalidOperationException(
                    $"Cannot clone Class value '{sourceValueId}' of immutable-only class '{sourceClassId}'. Immutable Classes cannot produce writable clones.");
            }
            var store = sourceOwnership ?? (TryGetValueOwnership(sourceValueId, out var inferredSourceOwnership)
                ? inferredSourceOwnership : NeoValueOwnership.Asset);
            if (store is NeoValueOwnership.Asset or NeoValueOwnership.Session && EnclosingWritePlan is null
                && sourceMember is ClassMember { Payload: not NeoMemberPayloadKind.Partial } declaration)
            {
                EnsureVirtualReplayArgumentReady(sourceValueId);
                if (FlatCloneOf(store, sourceRow, declaration) is { } snapshot)
                {
                    // Native random streams need an identity before their first draw.
                    if (snapshot.CanDefer && tracker is not null && sourceClassId != NeoScript.NeoRandomContract.Class
                        && WorldKinds(sourceClassId).Length == 0)
                    {
                        local = NeoGeneratedTypesSupport.CreateLocalClone(this, tracker, snapshot);
                        return null;
                    }
                    var rows = new List<MemberValue>(snapshot.Fields.Length + 1);
                    var copy = snapshot.Stage(this, rows);
                    PublishConstructedSessionRows(rows);
                    return copy.id;
                }
            }
            return CloneOwnedValueGraphWithFreshIdsAtomic(NeoValueOwnership.Session, store,
                sourceRow.id, sourceMember, detached: true);
        }

        private string CloneOwnedValueGraphWithFreshIdsAtomic(
            NeoValueOwnership targetOwnership,
            NeoValueOwnership sourceOwnership,
            string sourceValueId,
            Member? sourceMember, ListenerCopyIntent intent = ListenerCopyIntent.IndependentCopy,
            Dictionary<string, string>? clonedValueIds = null,
            bool detached = false)
        {
            if (sourceMember is not ClassMember { Payload: NeoMemberPayloadKind.Partial })
                EnsureVirtualReplayArgumentReady(sourceValueId);
            if (EnclosingWritePlan is { } candidate)
            {
                var checkpoint = candidate.Open();
                try
                {
                    string copy = PrepareFreshClone(candidate, targetOwnership, sourceOwnership, sourceValueId, sourceMember, intent, clonedValueIds);
                    if (detached)
                        PlaceDetachedCopy(candidate, targetOwnership, copy, sourceOwnership, sourceValueId, sourceMember);
                    candidate.Close();
                    return copy;
                }
                catch
                {
                    candidate.Rollback(checkpoint);
                    throw;
                }
            }
            var plan = new NeoWritePlan(this);
            string result = PrepareFreshClone(plan, targetOwnership, sourceOwnership, sourceValueId, sourceMember, intent, clonedValueIds);
            if (detached)
                PlaceDetachedCopy(plan, targetOwnership, result, sourceOwnership, sourceValueId, sourceMember);
            if (!TryPublishFreshSessionClone(plan))
                plan.Commit();
            return result;
        }

        /// <summary>
        /// P127 §12.1. A parentless copy is an ownerless binding node: its
        /// root stamps the closed params its source's own members read in,
        /// whether the source stored a stamp or a typeSource, and its rows
        /// place under it rather than naming rows of the source's graph.
        /// </summary>
        private void PlaceDetachedCopy(
            NeoWritePlan plan,
            NeoValueOwnership ownership,
            string copyId,
            NeoValueOwnership sourceOwnership,
            string sourceValueId,
            Member? sourceMember)
        {
            if (!plan.Rows.TryGetValue((ownership, copyId), out MemberValue? root) || root?.classId is not string classId)
                return;
            if (root.genericBindings is null && root.typeSource is not null)
            {
                MemberValue source = plan.Resolve(sourceOwnership, sourceValueId)!;
                Dictionary<string, TypeBinding> env = NeoTypeSources.PlacedRowStamp(
                    this,
                    source.id,
                    source,
                    sourceMember ?? NeoGeneratedTypesSupport.UnplacedClassMember(this, classId, null),
                    id => plan.Resolve(id));
                IList<NeoSchemaClass> chain = ResolveClassInheritanceChain(classId);
                var stamp = new Dictionary<string, TypeBinding>(System.StringComparer.Ordinal);
                if (chain.Count > 0 && chain[0].genericParams is { } ownParams)
                    foreach (var param in ownParams)
                        if (env.TryGetValue(param.id, out TypeBinding? bound))
                            stamp[param.id] = bound;
                MemberValue stamped = CloneValueRow(root);
                stamped.genericBindings = stamp;
                stamped.typeSource = null;
                plan.Set(ownership, stamped, silent: true);
            }
            NeoTypeSources.PlaceOwnerless(this, plan, copyId);
        }

        /// <summary>
        /// Copies the graph a slot let go of to fresh Session rows, which its
        /// aliases then refer to. A row another slot still shares stays that
        /// row (P127 §8.1); when that is the root, nothing is copied and the
        /// root's id comes back.
        /// </summary>
        internal string StageClassRetention(
            NeoWritePlan plan, NeoValueOwnership sourceOwnership, string sourceValueId,
            Member member, Dictionary<(NeoValueOwnership scope, string id), string> retainedRows,
            HashSet<string>? removed = null)
        {
            EnsureVirtualReplayArgumentReady(sourceValueId);
            var kept = RetainedSharedRows(plan, sourceOwnership, sourceValueId, member, removed);
            // A slot outside the let-go graph holds all of it, so its row stays.
            if (kept is not null && kept.ContainsKey(sourceValueId))
                return sourceValueId;
            string copy = PrepareFreshClone(plan, NeoValueOwnership.Session, sourceOwnership, sourceValueId,
                member, ListenerCopyIntent.ConstructionProjection, retainedRows: retainedRows, kept: kept);
            MemberValue? row = plan.Resolve(NeoValueOwnership.Session, copy);
            if (row is { valueType: not null })
                NeoTypeSources.PlaceOwnerless(this, plan, copy);
            else if (row is { classId: not null, typeSource: not null })
                PlaceDetachedCopy(plan, NeoValueOwnership.Session, copy, sourceOwnership, sourceValueId, member);
            else if (row is { classId: null, typeSource: not null })
                NeoTypeSources.PlaceRetained(this, plan, copy, member);
            return copy;
        }

        // The destination owns its root row. Carry the fresh children and comparer
        // in its write payload so a rejected setter never publishes a partial copy.
        internal NeoValuePayload CopyCollectionPayload(NeoMember source, NeoValueOwnership ownership)
        {
            var plan = new NeoWritePlan(this);
            string id = PrepareFreshClone(plan, ownership, source.ownership, source.value!.id, source.member);
            MemberValue root = plan.Resolve(ownership, id)!;
            object? entries = root switch
            {
                ArrayMemberValue array => array.value,
                ObjectMemberValue dictionary => dictionary.value,
                _ => throw new InvalidOperationException("Expected a List, Set or Dictionary row."),
            };
            var children = new List<MemberValue>();
            foreach (var pair in plan.Rows)
            {
                if (pair.Value is { } child && child.id != id)
                    children.Add(child);
            }
            return new NeoValuePayload(entries, null, children) { comparer = root.comparer };
        }

        private string PrepareFreshClone(
            NeoWritePlan plan,
            NeoValueOwnership targetOwnership,
            NeoValueOwnership sourceOwnership,
            string sourceValueId,
            Member? sourceMember, ListenerCopyIntent intent = ListenerCopyIntent.IndependentCopy,
            Dictionary<string, string>? clonedValueIds = null,
            Dictionary<(NeoValueOwnership scope, string id), string>? retainedRows = null,
            IReadOnlyDictionary<string, Member?>? kept = null)
        {
            StageAdoptedPartitions(plan);
            using var copies = new ClonedValueOccurrence { Kept = kept };
            // Identity-seeded defaults must evaluate under the new identity,
            // matching what save/reload reconstructs without storing defaults.
            bool identitySensitive = identitySensitiveExpansionRoots.Contains(sourceValueId)
                || (TryFootprintRoot(sourceValueId, out var expansionRoot)
                    && identitySensitiveExpansionRoots.Contains(expansionRoot));
            if (!identitySensitive && !isReplayingVirtualInstance && candidateReplay is null
                && sourceMember is not ClassMember { Payload: NeoMemberPayloadKind.Partial }
                && plan.Resolve(sourceOwnership, sourceValueId) is ObjectMemberValue { classId: not null })
                copies.Snapshot = new ClonedGraph(targetOwnership);
            List<ClonedValueOccurrence>? repeatedCopies = null;
            string clonedId = CloneOwnedValueGraphWithFreshIds(
                plan, targetOwnership, sourceOwnership, sourceValueId, sourceMember,
                copies, new HashSet<string>(), ref repeatedCopies, clonedContainerId: null);
            var listenerMap = new NeoChangeListenerMap();
            var sourceRoots = new Dictionary<(NeoValueOwnership scope, string id), string>();
            CopyClonedListeners(plan, targetOwnership, copies, intent, listenerMap, sourceRoots);
            if (repeatedCopies is not null)
                foreach (var occurrence in repeatedCopies)
                    CopyClonedListeners(plan, targetOwnership, occurrence, intent, listenerMap, sourceRoots);
            if (listenerMap.Count > 0)
            {
                var root = CloneValueRow(plan.Resolve(targetOwnership, clonedId)!);
                root.copiedChangeListeners = listenerMap;
                plan.Set(targetOwnership, root, silent: true);
            }
            if (clonedValueIds is not null)
                foreach (var copy in copies.Values)
                    clonedValueIds[copy.Key.id] = copy.Value.id;
            if (retainedRows is not null)
                foreach (var copy in copies.Values)
                    retainedRows[copy.Key] = copy.Value.id;
            if (sourceMember is ClassMember { DeclaredClassId: { } declaredClassId })
                NameCopiedRootClass(plan, targetOwnership, clonedId, declaredClassId);
            if (copies.Snapshot is { } snapshot)
            {
                snapshot.Root = (ObjectMemberValue?)plan.Resolve(targetOwnership, clonedId);
                if (snapshot.Root is not null)
                {
                    snapshot.Rows[clonedId] = snapshot.Root;
                    CopyCloneDependencies(snapshot, copies);
                    if (repeatedCopies is not null)
                        foreach (var occurrence in repeatedCopies)
                            CopyCloneDependencies(snapshot, occurrence);
                    (plan.ClonedGraphs ??= new()).Add(snapshot);
                }
            }
            return clonedId;
        }

        private MemberValue FreshCopy(MemberValue sourceRow, string id, string? clonedContainerId = null)
        {
            NotePendingRead(sourceRow.id);
            MemberValue clone = CloneValueRow(sourceRow);
            clone.id = id;
            clone.changeListeners = null;
            clone.changeListenerEndpoints = null;
            clone.copiedChangeListeners = null;
            clone.copiedListenersAdopted = false;
            clone.sourceValueId = CopiedSourceId(sourceRow);
            clone.containerId = clonedContainerId;
            return clone;
        }

        private string ClonedGraphId(NeoValueOwnership ownership, MemberValue row, Member? member, ClonedValueOccurrence copies)
        {
            // An authored unordered list replaces the default entries. Its copy
            // would inherit them again at the replayed id.
            if (member is ListMember list && IsUnorderedList(list) && data.values.ContainsKey(row.id))
                return NeoGeneratedTypesSupport.NewRowId();
            // Keep an expansion's descendants in the copy's new namespace.
            // Giving every spine an unrelated id makes it an independent
            // constructor root, recursively replaying the same character parts.
            if ((!virtualFootprintByRoot.ContainsKey(row.id) || nestedReplayBoundaries.ContainsKey(row.id))
                && TryResolveVirtualPlacement(row.id, out var placement))
            {
                string root = placement.identityScope?.Root.Id ?? (nestedReplayBoundaries.TryGetValue(placement.rootId, out var boundary)
                    ? boundary.NamespaceRoot.id : placement.rootId);
                var rootScope = TryGetCommittedOwnership(root, out var resolvedScope) ? resolvedScope : ownership;
                if (copies.Values.TryGetValue((rootScope, root), out var rootCopy))
                {
                    if (placement.identity is { } knownIdentity && placement.identityScope is { } scope)
                        return VirtualValueId(copies.CopyScope(scope, rootCopy.id).Id, knownIdentity, copies.Hash);
                    // Fresh constructor rows cannot match that spine, so skip hashing them.
                    if (!IsDerivedValueId(row.id))
                        return NeoGeneratedTypesSupport.NewRowId();
                    string identity = VirtualSourceIdentity(row, placement.member, placement.path);
                    if (VirtualValueId(root, identity, copies.Hash) == row.id)
                        return VirtualValueId(rootCopy.id, identity, copies.Hash);
                    identity += ":" + placement.path;
                    if (VirtualValueId(root, identity, copies.Hash) == row.id)
                        return VirtualValueId(rootCopy.id, identity, copies.Hash);
                }
            }
            return NeoGeneratedTypesSupport.NewRowId();
        }

        private string CloneOwnedValueGraphWithFreshIds(
            NeoWritePlan plan,
            NeoValueOwnership targetOwnership,
            NeoValueOwnership sourceOwnership,
            string sourceValueId,
            Member? sourceMember,
            ClonedValueOccurrence copies,
            HashSet<string> path,
            ref List<ClonedValueOccurrence>? repeatedCopies,
            string? clonedContainerId,
            bool partial = false, bool virtualCopy = false)
        {
            partial |= sourceMember is ClassMember { Payload: NeoMemberPayloadKind.Partial }
                || IsAuthoredPartialValue(sourceValueId);
            if (copies.Kept is not null
                && sourceOwnership == targetOwnership
                && RetainedSharedRow(plan, targetOwnership, sourceValueId, copies, path, clonedContainerId) is { } sharedId)
                return sharedId;
            if (copies.Values.ContainsKey((sourceOwnership, sourceValueId)) && !path.Contains(sourceValueId))
            {
                var occurrence = new ClonedValueOccurrence(copies);
                string repeated = CloneOwnedValueGraphWithFreshIds(plan, targetOwnership, sourceOwnership, sourceValueId,
                    sourceMember, occurrence, path, ref repeatedCopies, clonedContainerId, partial, virtualCopy);
                (repeatedCopies ??= new()).Add(occurrence);
                return repeated;
            }
            if (!path.Add(sourceValueId))
            {
                throw new System.InvalidOperationException(
                    $"Cannot clone value graph rooted at '{sourceValueId}': an owned-value cycle reaches '{sourceValueId}'.");
            }
            try
            {
                if ((plan.HeldBy?.PendingRow(sourceOwnership, sourceValueId) ?? plan.Resolve(sourceOwnership, sourceValueId)) is not { } sourceRow)
                {
                    throw new System.InvalidOperationException(
                        $"Cannot clone value graph: owned value row '{sourceValueId}' does not exist.");
                }

                // The copy reads the plan's pending source as-is. Track its
                // inputs without flushing that plan while the clone is staged.
                string freshId = ClonedGraphId(sourceOwnership, sourceRow, sourceMember, copies);
                MemberValue clone = FreshCopy(sourceRow, freshId, clonedContainerId);
                copies.Values.Add((sourceOwnership, sourceValueId), (clone.id, sourceMember));
                clone.mapKey = copies.CopiedMapKey(sourceRow.mapKey);
                // P127 §12.1: a copied row reads its type from the copy of the
                // row its source named, which the walk above it already made.
                if (clone.typeSource is { ValueId: { } origin } sourced
                    && copies.TryResolve((sourceOwnership, origin), out string? originCopy))
                    clone.typeSource = sourced.Naming(originCopy!);
                // P127 §1.3: a box's payload owns rows as a field of its held
                // type; a held comparer or new object() owns none.
                bool ownsPayloadRows = true;
                if (sourceRow.valueType is not null)
                    ownsPayloadRows = (sourceMember = TypeRules.PayloadMemberOf(sourceMember, sourceRow)) is not null;

                switch (ownsPayloadRows ? clone : null)
                {
                    case ObjectMemberValue obj when obj.value is not null:
                        {
                            // The clone no longer has the source member's type context.
                            obj.classId ??= (sourceMember as ClassMember)?.defaultValue?.classId
                                ?? (sourceMember as ClassMember)?.DeclaredClassId;
                            var effectiveFields = obj.value;
                            if (!partial && sourceRow is ObjectMemberValue sourceObject)
                            {
                                // A constructor can clone a sparse shared value
                                // before its ordinary load-order replay has run.
                                // That replay publishes only rows this copy hasn't read.
                                bool current = plan.BaseRevision >= foreignWriteRevision;
                                EnsureVirtualReplayArgumentReady(sourceObject.id);
                                if (current)
                                    plan.Rebase();
                                foreach (var link in EnumerateConstructorSettledAggregateLinks(sourceObject, sourceMember))
                                    effectiveFields[link.schemaKey] = link.valueId;
                                if (TryResolveVirtualClassChildren(sourceObject.id, out var virtualChildren))
                                    foreach (var link in virtualChildren)
                                        if (!effectiveFields.ContainsKey(link.Key))
                                            effectiveFields[link.Key] = link.Value;
                            }
                            var remapped = new Dictionary<string, string>(effectiveFields.Count);
                            Member? keyMember = TryResolveDictionaryKeyMember(sourceMember, sourceRow);
                            bool omitsImmutable = false;
                            foreach (var pair in effectiveFields)
                            {
                                Member? childMember =
                                    TryResolveOwnedChildMember(sourceRow, sourceMember, pair.Key);
                                EnsureClonedPartitionLoaded(plan, childMember, sourceValueId);
                                // Authored Immutable values stay shared. Resolved
                                // per-instance defaults are copied into the virtual
                                // cache, never into writable storage.
                                if (childMember?.Storage == NeoMemberStorage.Immutable
                                    && !isReplayingVirtualInstance)
                                {
                                    if (((ObjectMemberValue)sourceRow).value!.ContainsKey(pair.Key) && data.values.ContainsKey(pair.Value))
                                        remapped[pair.Key] = pair.Value;
                                    else if (copies.Snapshot is { } snapshot)
                                    {
                                        string immutableId = CloneOwnedValueGraphWithFreshIds(plan,
                                            targetOwnership, NeoValueOwnership.Asset, pair.Value, childMember,
                                            copies, path, ref repeatedCopies, null, virtualCopy: true);
                                        if (!snapshot.Fields.TryGetValue(clone.id, out var defaults))
                                            snapshot.Fields[clone.id] = defaults = new();
                                        defaults[pair.Key] = immutableId;
                                    }
                                    else
                                        omitsImmutable = true;
                                    continue;
                                }
                                string key = keyMember is null ? pair.Key : CloneOwnedValueGraphWithFreshIds(
                                    plan, virtualCopy ? ChildOwnership(keyMember, NeoValueOwnership.Asset) : targetOwnership,
                                    ChildOwnership(keyMember, sourceOwnership), pair.Key, keyMember, copies, path,
                                    ref repeatedCopies, null, virtualCopy: virtualCopy && ChildOwnership(keyMember, NeoValueOwnership.Asset) == NeoValueOwnership.Asset);
                                NeoValueOwnership childOwnership = ChildValueOwnership(childMember, sourceOwnership, pair.Value);
                                remapped[key] = childMember is not null
                                    && plan.TryGet(
                                        childOwnership,
                                        pair.Value,
                                        out MemberValue? _)
                                        ? CloneOwnedValueGraphWithFreshIds(
                                            plan,
                                            virtualCopy ? ChildOwnership(childMember, NeoValueOwnership.Asset) : targetOwnership,
                                            childOwnership,
                                            pair.Value,
                                            childMember,
                                            copies,
                                            path, ref repeatedCopies,
                                            null,
                                            partial && childMember is ClassMember,
                                            virtualCopy && ChildOwnership(childMember, NeoValueOwnership.Asset) == NeoValueOwnership.Asset)
                                        : pair.Value;
                            }
                            obj.value = remapped;
                            if (omitsImmutable && !IsVirtualInstanceRoot(obj))
                                StampConstructionProvenance(obj, null, new Dictionary<string, JToken?>());
                            if (sourceRow is ObjectMemberValue constructedSource && obj.constructorArgs is not null)
                                foreach (var link in EnumerateConstructorSettledAggregateLinks(constructedSource, sourceMember))
                                    if (remapped.TryGetValue(link.schemaKey, out string? clonedChildId))
                                        obj.constructorArgs[link.parameterId] = new JValue(clonedChildId);
                            break;
                        }
                    case ArrayMemberValue arr when arr.value is not null:
                        {
                            // A Lookup row owns the row itself but its selections
                            // are reference edges and must retain their target ids.
                            if (sourceMember is LookupMember)
                                break;
                            // A tuple's elements each have their own member.
                            var tuple = sourceMember as TupleMember;
                            Member? entryMember = tuple is null ? TryResolveCollectionEntryMember(sourceMember) : null;
                            if (entryMember is null && tuple is null)
                                break;
                            var remapped = new string[arr.value.Length];
                            for (int i = 0; i < arr.value.Length; i++)
                            {
                                Member elementMember = entryMember
                                    ?? TryResolveTupleElementMember(tuple!, sourceRow, i)
                                    ?? throw new InvalidOperationException($"Cannot clone tuple element {i} of '{sourceValueId}': its declaration is missing.");
                                NeoValueOwnership entryOwnership =
                                    ChildValueOwnership(elementMember, sourceOwnership, arr.value[i]);
                                remapped[i] = plan.TryGet(entryOwnership, arr.value[i], out MemberValue? _)
                                    ? CloneOwnedValueGraphWithFreshIds(
                                        plan,
                                        virtualCopy ? ChildOwnership(entryMember, NeoValueOwnership.Asset) : targetOwnership,
                                        entryOwnership,
                                        arr.value[i],
                                        elementMember,
                                        copies,
                                        path, ref repeatedCopies,
                                        null, virtualCopy: virtualCopy && ChildOwnership(entryMember, NeoValueOwnership.Asset) == NeoValueOwnership.Asset)
                                    : arr.value[i];
                            }
                            arr.value = remapped;
                            break;
                        }
                }
                // P127 §9.5: an authored comparer's row is the collection's own.
                if (OwnedComparerValueId(sourceRow) is string comparerId
                    && plan.TryGet(sourceOwnership, comparerId, out MemberValue? _))
                {
                    clone.comparer = new NeoCollectionComparer
                    {
                        kind = NeoCollectionComparerKind.Value,
                        valueId = CloneOwnedValueGraphWithFreshIds(
                            plan,
                            targetOwnership,
                            sourceOwnership,
                            comparerId,
                            NeoTypeBindingViews.ComparerSlotMember,
                            copies,
                            path, ref repeatedCopies,
                            null),
                    };
                }

                if (copies.Snapshot is { } graph)
                {
                    graph.Rows[clone.id] = clone;
                    if (virtualCopy)
                        graph.Immutable.Add(clone.id);
                    else
                        graph.Stores[clone.id] = targetOwnership;
                }
                if (!virtualCopy)
                    plan.Set(targetOwnership, clone, silent: true);
                if (targetOwnership == NeoValueOwnership.Session && getterReadCapture is not null)
                    (getterConstructedRows ??= new HashSet<string>(System.StringComparer.Ordinal)).Add(clone.id);
                // A Session clone can outlive the Save-owned object whose
                // child was supplied as a constructor-only input. Retain that
                // replay dependency in the clone's Session store before the
                // source unlinks it.
                if (!virtualCopy && targetOwnership == NeoValueOwnership.Session && candidateReplay is null)
                    StageConstructorDependencies(plan, clone, targetOwnership);

                // Unordered list membership is stored on the member rows,
                // rather than as ids in the list's (empty) array payload.
                if (sourceMember is ListMember list
                    && IsUnorderedList(list))
                {
                    Member? entryMember = TryResolveCollectionEntryMember(sourceMember);
                    if (entryMember is not null)
                    {
                        NeoValueOwnership entryOwnership =
                            ChildOwnership(entryMember, sourceOwnership);
                        IEnumerable<string> memberIds = EnumerateContainerMemberValueIds(sourceOwnership, sourceValueId);
                        // An entry the store holds replaces the default one.
                        if (virtualEntriesByContainer.TryGetValue(sourceValueId, out var defaultEntries))
                            memberIds = System.Linq.Enumerable.Union(memberIds, new List<string>(defaultEntries).FindAll(
                                id => sourceOwnership == NeoValueOwnership.Asset || !GetWritableStore(sourceOwnership).values.ContainsKey(id)));
                        foreach (string memberId in memberIds)
                        {
                            CloneOwnedValueGraphWithFreshIds(
                                plan,
                                virtualCopy ? ChildOwnership(entryMember, NeoValueOwnership.Asset) : targetOwnership,
                                entryOwnership,
                                memberId,
                                entryMember,
                                copies,
                                path, ref repeatedCopies,
                                clone.id, virtualCopy: virtualCopy && ChildOwnership(entryMember, NeoValueOwnership.Asset) == NeoValueOwnership.Asset);
                        }
                    }
                }
                return clone.id;
            }
            finally
            {
                path.Remove(sourceValueId);
            }
        }

        /// <summary>
        /// A copy reads every row its source owns, including those in a
        /// partition nothing has read yet. Loading writes no row the plan holds.
        /// </summary>
        private void EnsureClonedPartitionLoaded(NeoWritePlan plan, Member? member, string sourceValueId)
        {
            if (member?.storageKey is null)
                return;
            bool current = plan.BaseRevision >= foreignWriteRevision;
            EnsureMemberPartitionLoaded(member, sourceValueId);
            if (current)
                plan.Rebase();
        }

        internal IEnumerable<string> EnumerateContainerMemberValueIds(
            NeoValueOwnership sourceOwnership,
            string containerId)
        {
            ProjectSaveData? store = null;
            if (sourceOwnership != NeoValueOwnership.Asset)
            {
                store = GetWritableStore(sourceOwnership);
                var (storeByContainer, _) = MembershipMaps(sourceOwnership);
                if (storeByContainer.TryGetValue(containerId, out var indexedStoreMembers))
                {
                    // Snapshot because deletion can remove members while
                    // consuming this iterator.
                    foreach (string memberId in new List<string>(indexedStoreMembers))
                    {
                        yield return memberId;
                    }
                }
            }

            if (!authoredEntriesByContainer.TryGetValue(containerId, out var authoredMembers))
            {
                yield break;
            }
            if (!data.values.TryGetValue(containerId, out var authoredContainer)
                || ResolveAuthoredOwnership(containerId, authoredContainer) != sourceOwnership)
            {
                yield break;
            }
            foreach (string memberId in authoredMembers)
            {
                // A stamped overlay already supplied its own membership above.
                if (store is not null && store.values.TryGetValue(memberId, out var overlay)
                    && (overlay.IsRemoved || overlay.containerId != null))
                    continue;
                if (!ReleasesEntry(sourceOwnership, memberId))
                    yield return memberId;
            }
        }

        /// <summary>
        /// Finds the authoritative owned parent edge for a value in one
        /// ownership graph. Wrapper instances are deliberately not
        /// consulted: they are only views and may not currently exist.
        /// </summary>
        internal bool TryFindOwnedParent(
            NeoValueOwnership childOwnership,
            string childValueId,
            [NotNullWhen(true)] out string? parentValueId) =>
            TryFindOwnedParent(childOwnership, childValueId, out parentValueId, out _);

        /// <summary>
        /// The one owned parent edge a row has in a strict tree. A row an
        /// unplaced graph shares has more; <see cref="TryFindOwnedParent(NeoValueOwnership, string, out string, out NeoValueOwnership)"/>
        /// chooses among them.
        /// </summary>
        private bool TryFindSingleOwnedParent(
            NeoValueOwnership childOwnership,
            string childValueId,
            [NotNullWhen(true)] out string? parentValueId,
            out NeoValueOwnership parentOwnership)
        {
            parentOwnership = childOwnership;
            // A held batch's pending collections own the entries they gained
            // and no longer own the ones they released; their rows say so
            // only once the batch commits.
            if (scriptWriteBatch?.TryGetEntryParent(childOwnership, childValueId, out parentValueId) == true)
                return parentValueId is not null;
            // Unordered-list ownership is an immutable membership stamp on
            // the child row itself. A candidate replay's constructor rows are
            // Session allocations of that candidate, not committed rows.
            MemberValue? child = null;
            IReadOnlyDictionary<string, MemberValue>? childRows = childOwnership switch
            {
                NeoValueOwnership.Session => sessionValues,
                // Asset rows are only authored, which the fallback below reads.
                NeoValueOwnership.Asset => null,
                _ => GetWritableStore(childOwnership).values,
            };
            if (childRows?.TryGetValue(childValueId, out child) != true
                && data.values.TryGetValue(childValueId, out var authoredChild)
                && ResolveAuthoredOwnership(childValueId, authoredChild) == childOwnership)
            {
                child = authoredChild;
            }
            if (candidateReadPlan?.Rows.TryGetValue((childOwnership, childValueId), out MemberValue? proposedChild) == true)
                child = proposedChild;
            if (EffectiveContainer(child) is { Length: > 0 } ownerId)
            {
                parentValueId = ownerId;
                if (TryFindContainerOwnership(parentValueId!, childOwnership, out NeoValueOwnership containerOwnership))
                    parentOwnership = containerOwnership;
                return true;
            }
            bool virtualHit = TryResolveVirtualPlacement(
                    childValueId,
                    out VirtualClassPlacement virtualPlacement)
                && virtualPlacement.ownership == childOwnership
                && CandidateRetainsVirtualParent(childValueId, virtualPlacement)
                && !VirtualParentRebound(childValueId, virtualPlacement);
            if (virtualHit)
            {
                parentValueId = virtualPlacement!.parentValueId;
                parentOwnership = virtualPlacement.parentOwnership;
                return true;
            }

            if (TryFindOwningParentRow(childOwnership, childValueId, out parentValueId, out parentOwnership))
                return true;

            return TryFindBindingOwner(childOwnership, childValueId, out parentValueId);
        }

        /// <summary>
        /// The member or static binding that holds <paramref name="childValueId"/>
        /// directly, as <c>member:id</c> or <c>static:id</c>.
        /// </summary>
        private bool TryFindBindingOwner(
            NeoValueOwnership childOwnership,
            string childValueId,
            [NotNullWhen(true)] out string? parentValueId)
        {
            if (DeclaredRootOwner(childOwnership, childValueId) is { } declaration)
            {
                parentValueId = $"member:{declaration.id}";
                return true;
            }

            // Class-owned members are independent owning roots. Their active
            // Save/Session overlay binding may differ from member.valueId,
            // so it participates in strict-tree ownership like an ordinary
            // member root. Without this check a constructor could attach a
            // Session-static aggregate beneath a second parent.
            if (TryFindStaticOwner(childOwnership, childValueId, out Member? staticOwner))
            {
                parentValueId = $"static:{staticOwner.id}";
                return true;
            }

            parentValueId = null;
            return false;
        }

        internal bool HasMemberRoot(NeoValueOwnership ownership, string valueId) =>
            DeclaredRootOwner(ownership, valueId, instanceOnly: true) is not null
            || TryFindStaticOwner(ownership, valueId, out _);

        private Member? DeclaredRootOwner(NeoValueOwnership childOwnership, string childValueId, bool instanceOnly = false)
        {
            // Member valueIds are also owning roots, including schema
            // placements whose wrappers have never been instantiated.
            if (ValueInferenceIndex.MembersByValueId.TryGetValue(childValueId, out var memberCandidates))
                foreach (Member candidate in memberCandidates)
                {
                    if (instanceOnly && candidate.Modifier == NeoMemberModifierKind.Static)
                        continue;
                    NeoValueOwnership effective;
                    if (ConcreteDeclaredOwnership(candidate) is NeoValueOwnership declared)
                    {
                        effective = declared;
                    }
                    else if (data.values.TryGetValue(childValueId, out var authoredRoot))
                    {
                        effective = ResolveAuthoredOwnership(childValueId, authoredRoot);
                    }
                    else
                    {
                        effective = NeoValueOwnership.Asset;
                    }
                    if (effective == childOwnership)
                        return candidate;
                }
            return null;
        }

        // A write that put another value in the field, or took this one out of
        // the list, moved it out: the placement names where it was expanded,
        // not who holds it now.
        private bool VirtualParentRebound(string childId, VirtualClassPlacement placement)
        {
            if (placement.schemaKey is string key)
                return TryGetValue(placement.parentOwnership, placement.parentValueId, out ObjectMemberValue? parent)
                    && parent.StoredFieldId(key) is { } next
                    && next != childId;
            return TryGetWritableValue(placement.parentOwnership, placement.parentValueId, out MemberValue? stored)
                && stored is ArrayMemberValue { value: not null } list
                && !ArrayHolds(list, childId)
                && OwnedComparerValueId(list) != childId;
        }

        private bool CandidateRetainsVirtualParent(string childId, VirtualClassPlacement placement)
        {
            if (candidateReadPlan?.Rows.TryGetValue((placement.parentOwnership, placement.parentValueId), out MemberValue? parent) != true)
                return true;
            if (parent is null)
                parent = candidateReadPlan.Resolve(placement.parentOwnership, placement.parentValueId);
            if (parent is null || parent.IsRemoved)
                return false;
            if (parent is ObjectMemberValue obj)
            {
                if (placement.schemaKey is string key)
                {
                    if (obj.StoredFieldId(key) is { } next)
                        return next == childId
                            && TryResolveOwnedChildMember(obj, null, key) is Member member
                            && ChildOwnership(member, placement.parentOwnership) == placement.ownership;
                    // Omission inherits the field. Real recipe changes prepare
                    // replay before import; a bare plan must not treat an
                    // unresolved recipe's old child as a free-standing value.
                    return true;
                }
                return obj.StoresChild(childId)
                    || obj.HasField(childId)
                        && TryInferMemberForValueId(obj.id, out Member? owner)
                        && TryResolveDictionaryKeyMember(owner, obj) is not null;
            }
            return parent is ArrayMemberValue array && ArrayHolds(array, childId);
        }

        private bool TryFindContainerOwnership(string id, NeoValueOwnership childOwnership, out NeoValueOwnership ownership)
        {
            ownership = childOwnership;
            if (!TryInferMemberForValueId(id, out Member? member) || member is not ListMember list || !IsUnorderedList(list))
                return false;
            if (Matches(NeoValueOwnership.Session, sessionData.values.GetValueOrDefault(id)))
            {
                ownership = NeoValueOwnership.Session;
                return true;
            }
            if (Matches(NeoValueOwnership.Save, saveData.values.GetValueOrDefault(id)))
            {
                ownership = NeoValueOwnership.Save;
                return true;
            }
            if (Matches(NeoValueOwnership.User, userSource.userData.values.GetValueOrDefault(id)))
            {
                ownership = NeoValueOwnership.User;
                return true;
            }
            if (data.values.TryGetValue(id, out var authored))
            {
                NeoValueOwnership authoredScope = ResolveAuthoredOwnership(id, authored);
                if (Matches(authoredScope, authored))
                {
                    ownership = authoredScope;
                    return true;
                }
            }
            if (TryResolveVirtualOwnership(id, out NeoValueOwnership virtualScope)
                && TryGetValue(virtualScope, id, out MemberValue? virtualRow)
                && Matches(virtualScope, virtualRow))
            {
                ownership = virtualScope;
                return true;
            }
            return false;

            bool Matches(NeoValueOwnership scope, MemberValue? row)
            {
                if (candidateReadPlan?.Rows.TryGetValue((scope, id), out MemberValue? proposed) == true)
                    row = proposed;
                return row is ArrayMemberValue { value: not null } && !row.IsRemoved
                    && TryResolveCollectionEntryMember(list, row) is Member entry
                    && ChildOwnership(entry, scope) == childOwnership;
            }
        }

        // A static resolves to its proposed binding, else its store binding,
        // else its authored valueId. Only members named by one of those three
        // sources can be bound to this child, so resolve just those instead of
        // every static in the schema.
        private bool TryFindStaticOwner(
            NeoValueOwnership ownership,
            string valueId,
            [NotNullWhen(true)] out Member? owner)
        {
            if (ConstructionOfValue(ownership, valueId) is { } construction && TryGetMember(construction.memberId, out var constructedMember))
            {
                owner = NeoGenericResolution.SubstituteMember(this, constructedMember,
                    NeoInterfaceDispatch.Of(this).Environment(construction.construction));
                return true;
            }
            if (ValueInferenceIndex.MembersByValueId.TryGetValue(valueId, out var declared))
            {
                foreach (Member member in declared)
                {
                    if (member.Modifier == NeoMemberModifierKind.Static
                        && IsStaticBoundTo(member, ownership, valueId))
                    {
                        owner = member;
                        return true;
                    }
                }
            }
            if (ownership != NeoValueOwnership.Asset
                && CurrentStaticBindings().staticByBoundValue.TryGetValue((ownership, valueId), out string? boundMemberId)
                && TryGetMember(boundMemberId, out Member? storeOwner)
                && storeOwner.Modifier == NeoMemberModifierKind.Static
                && IsStaticBoundTo(storeOwner, ownership, valueId))
            {
                owner = storeOwner;
                return true;
            }
            if (candidateReadPlan is not null)
            {
                foreach (var proposed in candidateReadPlan.Bindings)
                {
                    if (proposed.Key.ownership == ownership
                        && proposed.Value.present
                        && proposed.Value.valueId == valueId
                        && TryGetMember(proposed.Key.memberId, out Member? bound)
                        && bound.Modifier == NeoMemberModifierKind.Static
                        && IsStaticBoundTo(bound, ownership, valueId))
                    {
                        owner = bound;
                        return true;
                    }
                }
            }
            owner = null;
            return false;
        }

        // Hash buckets depend on stored key and comparer state. Classify the
        // row after capture so a getter replay and a direct read agree. A
        // runtime static can have a derived id absent from the authored index.
        internal void ExcludeStaticHashInputs(HashSet<string> reads) =>
            reads.RemoveWhere(staticHashInput ??= IsStaticHashInput);

        private System.Predicate<string>? staticHashInput;

        private bool IsStaticHashInput(string id)
        {
            // A signal and a real row can coalesce in either order in the capture.
            if (staticSignals.Contains(id))
                return !HoldsRow(id);
            if (TryInferDirectMemberForValueId(id, out var member))
                return IsStaticValue(member);
            var bindings = CurrentStaticBindings().staticByBoundValue;
            foreach (var store in WritableStores)
                if (bindings.TryGetValue((store, id), out string? bound) && TryGetMember(bound, out member))
                    return IsStaticValue(member);
            return false;

            static bool IsStaticValue(Member declaration) => declaration.Modifier == NeoMemberModifierKind.Static
                && (declaration.kind == MemberKind.String || NeoTypeRules.IsValueKind(declaration.kind));
        }

        /// <summary>The writable stores' static bindings, indexed as of <see cref="revision"/>.</summary>
        private sealed class StaticBindingIndex
        {
            // This client's writes and its user client's.
            internal (long own, long user) revision = (-1, -1);
            internal readonly Dictionary<(NeoValueOwnership, string), string> staticByBoundValue = new();
            internal bool? anyReleasedDefault;
        }

        private readonly StaticBindingIndex staticBindingIndex = new();
        // Binding identity only changes on rebind, not when a static's payload
        // changes. Save clients also read their attached user's bindings.
        internal long StaticBindingRevision
        {
            get; private set;
        }

        private StaticBindingIndex CurrentStaticBindings()
        {
            var revision = (StaticBindingRevision, userSource.StaticBindingRevision);
            if (staticBindingIndex.revision == revision)
                return staticBindingIndex;
            staticBindingIndex.revision = revision;
            staticBindingIndex.anyReleasedDefault = null;
            staticBindingIndex.staticByBoundValue.Clear();
            foreach (NeoValueOwnership ownership in WritableStores)
            {
                foreach (var binding in GetWritableStore(ownership).staticBindings)
                {
                    if (binding.Value is string boundValueId)
                        staticBindingIndex.staticByBoundValue.TryAdd((ownership, boundValueId), binding.Key);
                }
            }
            return staticBindingIndex;
        }

        /// <summary>
        /// P112 §4.1. Whether any static's authored default is released, so a
        /// reference read walks its target's holders only once one is.
        /// </summary>
        internal bool AnyReleasedStaticDefault()
        {
            if (candidateReadPlan is not null && candidateReadPlan.Bindings.Count > 0)
                return true;
            StaticBindingIndex index = CurrentStaticBindings();
            index.anyReleasedDefault ??= ReleasesStaticDefault();
            return index.anyReleasedDefault.Value;
        }

        private bool ReleasesStaticDefault()
        {
            foreach (NeoValueOwnership ownership in WritableStores)
            {
                foreach (var binding in GetWritableStore(ownership).staticBindings)
                {
                    if (TryGetMember(binding.Key, out Member? member)
                        && member.valueId is { } authored
                        && binding.Value != authored
                        && IsReleasedStaticDefault(authored))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// P112 §4.1. Whether <paramref name="valueId"/> is only statics'
        /// authored default, which every one of them has been rebound off.
        /// </summary>
        internal bool IsReleasedStaticDefault(string valueId)
        {
            if (!ValueInferenceIndex.MembersByValueId.TryGetValue(valueId, out var declared))
                return false;
            bool released = false;
            foreach (Member member in declared)
            {
                if (member.Modifier != NeoMemberModifierKind.Static)
                    return false;
                if (TryResolveStaticBinding(member.id, out _, out _, out string? bound) && bound == valueId)
                    return false;
                released = true;
            }
            return released;
        }

        private bool IsStaticBoundTo(Member member, NeoValueOwnership ownership, string valueId) =>
            TryResolveStaticBinding(
                member.id,
                out _,
                out NeoValueOwnership staticOwnership,
                out string? staticValueId)
            && staticOwnership == ownership
            && staticValueId == valueId;

        /// <summary>
        /// Verifies one already schema-validated owned edge without performing
        /// the global parent search. Constructor allocation cleanup uses this
        /// to guard its short-lived parent links against subsequent mutation:
        /// a stale link falls back to <see cref="TryFindOwnedParent"/>.
        /// </summary>
        /// <param name="ownedChildren">
        /// Each parent's owned child ids, filled on first use. Cleanup checks
        /// every root it constructed, often under one parent, which a scan of
        /// that parent per root would make N².
        /// </param>
        internal bool StillHasOwnedChildReference(
            NeoValueOwnership ownership,
            string parentValueId,
            string childValueId,
            Dictionary<string, HashSet<string>?> ownedChildren)
        {
            if (!ownedChildren.TryGetValue(parentValueId, out HashSet<string>? children))
                ownedChildren[parentValueId] = children = OwnedChildReferences(ownership, parentValueId);
            if (children is null)
                return false;
            if (TryGetValue(
                    ownership,
                    childValueId,
                    out MemberValue? child)
                && EffectiveContainer(child) == parentValueId)
            {
                return true;
            }
            return children.Contains(childValueId);
        }

        private HashSet<string>? OwnedChildReferences(NeoValueOwnership ownership, string parentValueId)
        {
            if (!TryGetValue(ownership, parentValueId, out MemberValue? parent))
                return null;
            var children = new HashSet<string>(System.StringComparer.Ordinal);
            foreach (var link in EnumerateOwnedChildLinks(parent!, null))
                children.Add(link.valueId);
            TryInferMemberForValueId(parentValueId, out Member? parentMember);
            foreach (var link in EnumerateOwnedChildLinks(parent!, parentMember))
                children.Add(link.valueId);
            return children;
        }

        /// <summary>
        /// Whether reclaiming Session root <paramref name="valueId"/> could
        /// remove anything: a write that moved it out left no row behind.
        /// </summary>
        internal bool HoldsSessionRoot(string valueId) =>
            candidateReplay is not null || sessionData.values.ContainsKey(valueId);

        /// <summary>Whether a constructor argument of <paramref name="obj"/> names <paramref name="valueId"/>.</summary>
        private static bool ConstructorArgsReference(ObjectMemberValue obj, string valueId)
        {
            if (obj.constructorArgs is null)
                return false;
            foreach (JToken? token in obj.constructorArgs.Values)
            {
                if (ConstructorArgumentRowId(token) == valueId)
                    return true;
            }
            return false;
        }

        private bool MightReferenceChildValueId(
            MemberValue parent,
            string childValueId)
        {
            switch (parent)
            {
                case ObjectMemberValue obj:
                    if (obj.StoresChild(childValueId)
                        || obj.classId is null && obj.HasField(childValueId))
                        return true;
                    return ConstructorArgsReference(obj, childValueId);
                case ArrayMemberValue arr when arr.value is not null:
                    return ArrayHolds(arr, childValueId);
                default:
                    return false;
            }
        }

        private bool TryFindOwningParentRow(
            NeoValueOwnership childOwnership,
            string childValueId,
            [NotNullWhen(true)] out string? parentValueId,
            out NeoValueOwnership parentOwnership, NeoWriteBatch? removalBatch = null)
        {
            bool found = CollectOwningParentRows(childOwnership, childValueId, null, out var first, removalBatch);
            parentValueId = first.id;
            parentOwnership = found ? first.ownership : childOwnership;
            return found;
        }

        /// <summary>
        /// The rows that own <paramref name="childValueId"/>: the first one,
        /// or each one into <paramref name="into"/> when given. A pending
        /// collection's row is read as the batch will commit it.
        /// </summary>
        private bool CollectOwningParentRows(
            NeoValueOwnership childOwnership,
            string childValueId,
            List<(string id, NeoValueOwnership ownership)>? into,
            out (string? id, NeoValueOwnership ownership) first, NeoWriteBatch? removalBatch = null)
        {
            // The placement index is a conservative set of payload references,
            // not proof of ownership. Inspect each candidate in BOTH writable
            // stores and still validate its schema edge.
            HashSet<string> candidates = RentIdSet();
            NeoWriteBatch? pending = into is null ? null : scriptWriteBatch;
            bool found = false;
            (string? id, NeoValueOwnership ownership) firstFound = (null, childOwnership);
            try
            {
                CollectPlacementParents(childValueId, candidates);
                candidateReadPlan?.CollectParentCandidates(childValueId, candidates);
                candidateReplay?.CollectParents(childValueId, candidates);
                pending?.CollectPendingCollectionIds(candidates);
                foreach (NeoValueOwnership scope in WritableParentScopes)
                    foreach (string id in candidates)
                    {
                        if (WritableParent(scope, id) is { IsRemoved: false } row
                            && OwnsChildEdge(id, row, scope, childOwnership, childValueId, removalBatch)
                            && Found(id, scope))
                        {
                            first = firstFound;
                            return true;
                        }
                    }
                foreach (string id in candidates)
                {
                    if (!data.values.TryGetValue(id, out var row))
                        continue;
                    NeoValueOwnership ownership = ResolveAuthoredOwnership(id, row);
                    // A shadow replaces the authored edge only in its own store.
                    if (ownership != NeoValueOwnership.Asset
                        && WritableParent(ownership, id) is not null)
                        continue;
                    if (OwnsChildEdge(id, row, ownership, childOwnership, childValueId, removalBatch)
                        && Found(id, ownership))
                    {
                        first = firstFound;
                        return true;
                    }
                }
            }
            finally
            {
                ReturnIdSet(candidates);
            }
            first = firstFound;
            return found;

            bool Found(string id, NeoValueOwnership scope)
            {
                if (!found)
                    firstFound = (id, scope);
                found = true;
                if (into is null)
                    return true;
                into.Add((id, scope));
                return false;
            }

            // A candidate replay's constructor rows are Session allocations of
            // that candidate, so its own members' rows are owned there.
            MemberValue? WritableParent(NeoValueOwnership scope, string id) =>
                pending?.PendingRow(scope, id)
                ?? (candidateReadPlan?.Rows.TryGetValue((scope, id), out MemberValue? proposed) == true
                    ? proposed
                    : (scope == NeoValueOwnership.Session ? sessionValues : GetWritableStore(scope).values).GetValueOrDefault(id));
        }

        internal static readonly NeoValueOwnership[] WritableParentScopes =
        {
            NeoValueOwnership.Session,
            NeoValueOwnership.Save,
            NeoValueOwnership.User,
        };

        private bool OwnsChildEdge(
            string parentId,
            MemberValue parent,
            NeoValueOwnership parentOwnership,
            NeoValueOwnership childOwnership,
            string childValueId, NeoWriteBatch? removalBatch = null)
        {
            // Member inference walks schema/value paths and is materially
            // more expensive than inspecting a row payload. Almost every row
            // is irrelevant to a particular child, so reject those first.
            // We still resolve the schema for an actual payload match below,
            // which is what distinguishes owned Class/List/Dictionary edges
            // from lookup/reference edges.
            bool indexedReference = HasIndexedChildReference(parentId, parent, parentOwnership, childValueId);
            if (!indexedReference && !MightReferenceChildValueId(parent, childValueId))
                return false;
            // A concrete Class field states its own ownership. Infer the
            // parent's placement only for generic fields and aggregate rows.
            if (parent is ObjectMemberValue { classId: { } objectClassId, HasPayload: true } obj)
            {
                bool resolved = true;
                foreach (var field in new ObjectMemberValue.StoredFields(obj))
                {
                    if (field.Value != childValueId)
                        continue;
                    if (ResolveInstanceSurfaceMember(objectClassId, field.Key)?.member is not Member fieldMember
                        || NeedsOwnedMemberContext(fieldMember))
                        resolved = false;
                    else if (HoldsChild(fieldMember))
                        return true;
                }
                // Moving a Session graph into Save checks each child for a
                // second owner. A closed field also settles a negative match
                // when no box, comparer or constructor can supply another edge.
                if (resolved && obj.valueType is null && OwnedComparerValueId(obj) != childValueId
                    && SettledAggregateConstructor(obj) is null)
                    return false;
            }
            Member? parentMember = TryInferMemberForValueId(
                parentId,
                out Member? inferredParent, parentOwnership)
                    ? inferredParent
                    : removalBatch?.RemovalMember(parentOwnership, parentId, parent);
            if (indexedReference)
            {
                Member? entry = parentMember switch
                {
                    ListMember when parent is ArrayMemberValue => TryResolveCollectionEntryMember(parentMember),
                    DictionaryMember when parent is ObjectMemberValue { constructorArgs: null } =>
                        IndexedCollectionChild(parentMember, parent, childValueId),
                    _ => null,
                };
                if (entry is not null)
                    return HoldsChild(entry);
            }
            foreach (var ownedChild in new OwnedChildLinks(this, parent, parentMember, storedOnly: true))
            {
                if (ownedChild.valueId == childValueId && HoldsChild(ownedChild.member))
                    return true;
            }
            return false;

            bool HoldsChild(Member? member)
            {
                NeoValueOwnership declared = ChildOwnership(member, parentOwnership);
                return declared == childOwnership
                    || declared == NeoValueOwnership.Session && childOwnership == PersistedOwnership
                        && IsSharedIntoSave(childValueId);
            }
        }

        // The placement index proves payload membership, not ownership. Only a
        // current committed row may use it; OwnsChildEdge still checks its schema.
        private bool HasIndexedChildReference(
            string parentId, MemberValue parent, NeoValueOwnership ownership, string childId)
        {
            if (ownership != NeoValueOwnership.Asset
                && ReferenceEquals(GetWritableStore(ownership).values.GetValueOrDefault(parentId), parent))
            {
                return HasPlacementParent(IndexedPlacementParents(ownership, childId), parentId);
            }
            if (parent is ArrayMemberValue array && candidateReadPlan?.IndexesEntry(array, childId) == true)
                return true;
            if (!ReferenceEquals(data.values.GetValueOrDefault(parentId), parent)
                || ResolveAuthoredOwnership(parentId, parent) != ownership
                || !ValueInferenceIndex.Parents.TryGetValue(childId, out var parents))
                return false;
            foreach (var candidate in parents)
                if (candidate.Key == parentId && ReferenceEquals(candidate.Value, parent))
                    return true;
            return false;
        }

        /// <summary>The store an authored row belongs to; false when no authored row has <paramref name="valueId"/>.</summary>
        internal bool TryGetAuthoredRowOwnership(string valueId, out NeoValueOwnership ownership)
        {
            if (data.values.TryGetValue(valueId, out var row))
            {
                ownership = ResolveAuthoredOwnership(valueId, row);
                return true;
            }
            ownership = default;
            return false;
        }

        private NeoValueOwnership ResolveAuthoredOwnership(
            string valueId,
            MemberValue row)
        {
            if (authoredOwnership.TryGetValue(valueId, out NeoValueOwnership ownership))
            {
                return ownership;
            }
            if (row is ObjectMemberValue obj
                && obj.classId is string runtimeClassId
                && TryResolveSchemaClassAllowedOwnership(runtimeClassId, out ownership))
            {
                return ownership;
            }
            return NeoValueOwnership.Asset;
        }

        private static InvalidOperationException PlacementOwnershipConflict(string id) =>
            new($"Object '{id}' has rows already owned by the destination graph.");

        private bool HasDestinationConflict(NeoValueOwnership targetOwnership, string valueId, HashSet<string> visited)
        {
            ProjectSaveData targetStore = GetWritableStore(targetOwnership);
            bool targetHit = targetStore.values.ContainsKey(valueId)
                || data.values.TryGetValue(valueId, out var authored)
                    && ResolveAuthoredOwnership(valueId, authored) == targetOwnership;
            return targetHit || TryFindOwnedParent(targetOwnership, valueId, out string? owner)
                && !visited.Contains(owner!);
        }

        // A clean promotion visits each row after its parent and stages
        // exactly two changes per id. Check isolation while both rows and
        // the parent's destination are already in hand.
        private bool IsLocalTransferRow(NeoWritePlan plan, MemberValue row, MemberValue? source, bool root)
        {
            string id = row.id;
            if (source is null || source.containerId is not null
                || source.IsRemoved || row.IsRemoved || source.classId != row.classId || data.values.ContainsKey(id)
                || userSource.userData.values.ContainsKey(id) || saveData.values.ContainsKey(id)
                || sharedValueIds.ContainsKey(id) || TryFootprintRoot(id, out _)
                || virtualFootprintByRoot.ContainsKey(id) || TryResolveVirtualPlacement(id, out _)
                || !root && (row.containerId is not null || row is ObjectMemberValue
                    && (row.classId is null || WorldKinds(row.classId).Length != 0))
                || !ReferenceEquals(source, row) && row is ObjectMemberValue obj
                    && (source is not ObjectMemberValue previous || ChangesConstruction(previous, obj)
                        || !NeoSemanticJson.MapsEqual(previous.value, obj.value))
                || TryFindBindingOwner(PersistedOwnership, id, out _))
                return false;
            // Every incoming edge must come from the moving tree. A shared
            // or foreign parent needs the full ownership check.
            var sessionParent = IndexedPlacementParents(NeoValueOwnership.Session, id);
            return sessionParent is not HashSet<string>
                && IndexedPlacementParents(NeoValueOwnership.Save, id) is null
                && IndexedPlacementParents(NeoValueOwnership.User, id) is null
                && !ValueInferenceIndex.Parents.ContainsKey(id)
                && (sessionParent is not string parent
                    || plan.Rows.ContainsKey((PersistedOwnership, parent)));
        }

        private void PromoteValueGraph(
            NeoWritePlan plan,
            NeoValueOwnership sourceOwnership,
            NeoValueOwnership targetOwnership,
            string valueId,
            HashSet<string> visited, ref int localRows,
            Member? sourceMember, string? placementRoot,
            string? containerId = null, string? mapKey = null)
        {
            if (!visited.Add(valueId))
                return;
            // Outside a batch or replay the plan shadows exactly one Session
            // store. Keep its original row for the transfer and equality checks.
            MemberValue? source = null;
            MemberValue? row;
            if (localRows >= 0)
            {
                sessionValues.TryGetValue(valueId, out source);
                if (!plan.Rows.TryGetValue((sourceOwnership, valueId), out row))
                    row = source;
            }
            else
            {
                row = plan.HeldBy?.PendingRow(sourceOwnership, valueId);
                if (row is null)
                    plan.TryGetWritable(sourceOwnership, valueId, out row);
            }
            if (row is null)
                return;

            if (placementRoot is not null)
            {
                if (localRows >= 0 && IsLocalTransferRow(plan, row, source, placementRoot == valueId))
                {
                    if (localRows == 0 && row is ObjectMemberValue { value: { } fields })
                    {
                        int size = fields.Count + 1;
                        plan.ReserveTransfer(size);
                        visited.EnsureCapacity(size);
                    }
                    localRows++;
                }
                else
                {
                    localRows = -1;
                    if (HasDestinationConflict(targetOwnership, valueId, visited))
                        throw PlacementOwnershipConflict(placementRoot);
                }
            }

            // Promotion changes residency, not the logical value. A staged edit
            // made before promotion still participates in the notification batch.
            bool unchanged = ReferenceEquals(source, row) || !TryGetCommittedValue(sourceOwnership, valueId, out MemberValue? committed)
                || NeoSemanticJson.MemberRowsEqual(committed, row, ignoreChangeListeners: true);
            Random.PreserveInstanceOnMove(plan, sourceOwnership, valueId, targetOwnership, valueId);
            MemberValue copy = localRows >= 0 ? row.CopySharingPayload() : CloneValueRow(row);
            if (containerId is not null)
            {
                if (placementRoot == valueId)
                {
                    if (!string.IsNullOrEmpty(row.containerId) && row.containerId != containerId)
                        throw new InvalidOperationException($"Value '{valueId}' already belongs to unordered list '{row.containerId}'.");
                    copy.containerId = containerId;
                }
                unchanged &= copy.containerId == row.containerId && row.mapKey == mapKey;
                copy.mapKey = mapKey;
            }
            plan.Set(targetOwnership, copy, silent: unchanged, explicitPartition: containerId is not null);
            // A proven local scalar has no ownership edges, unordered
            // entries or virtual overlays. Its destination write checked the
            // same id and observed any pending script writes already.
            if (localRows >= 0 && row is not (ArrayMemberValue or ObjectMemberValue)
                && row.comparer is null && row.valueType is null && sourceMember is not ListMember)
            {
                plan.RemoveTransferredLeaf(valueId);
                return;
            }
            foreach (var child in EnumerateOwnedChildLinks(row, sourceMember))
            {
                // Inherited children follow the adopted root. Explicit Session
                // members stay transient; explicit Save children created in the
                // construction Session graph move into their declared store.
                NeoValueOwnership childTarget = ChildOwnership(child.member, targetOwnership);
                if (childTarget != targetOwnership)
                    continue;
                PromoteValueGraph(
                    plan,
                    sourceOwnership,
                    targetOwnership,
                    child.valueId,
                    visited, ref localRows,
                    child.member, placementRoot, child.member is null ? null : containerId,
                    containerId is null || child.member is null ? null : ResolveCreatedValueMapKey(child.member, mapKey, valueId));
            }
            if (sourceMember is ListMember list && IsUnorderedList(list)
                && TryResolveCollectionEntryMember(list, row) is Member entry
                && ChildOwnership(entry, targetOwnership) == targetOwnership)
            {
                var entries = new HashSet<string>(EnumerateContainerMemberValueIds(sourceOwnership, valueId));
                entries.UnionWith(plan.ContainerCandidates(valueId));
                foreach (string id in entries)
                    PromoteValueGraph(plan, sourceOwnership, targetOwnership, id, visited, ref localRows, entry, placementRoot, containerId,
                        containerId is null ? null : ResolveCreatedValueMapKey(entry, mapKey, valueId));
            }
            if (WrittenVirtualOverlays(plan, sourceOwnership, targetOwnership, valueId) is { } overlays)
            {
                var known = new Dictionary<string, string?> { [valueId] = mapKey };
                foreach (var overlay in overlays)
                    PromoteValueGraph(plan, sourceOwnership, targetOwnership, overlay.valueId, visited, ref localRows, overlay.member, placementRoot, containerId,
                        containerId is null ? null : OverlayMapKey(overlay, valueId, known));
            }
            plan.Remove(sourceOwnership, valueId);
            plan.HeldBy?.Rehome(valueId, sourceOwnership, targetOwnership);
        }

        /// <summary>
        /// A sparse instance's writes over its construction: rows at its
        /// virtual ids, and at its nested roots', in the store of the root.
        /// They travel with the root into <paramref name="targetOwnership"/>,
        /// as its stored children do. An entry added to a constructed
        /// unordered list carries that list's id, since the list itself may
        /// have no row to follow. Null for a row with none.
        /// </summary>
        private List<(string valueId, Member member, string? listId)>? WrittenVirtualOverlays(
            NeoWritePlan plan,
            NeoValueOwnership sourceOwnership,
            NeoValueOwnership targetOwnership,
            string rootId,
            List<(string valueId, Member member, string? listId)>? found = null)
        {
            if (virtualValueIdsByRoot.TryGetValue(rootId, out var ids))
            {
                // For a disjoint expansion only pins and overrides staged by
                // this plan can move. A different overlay or a read capture
                // must still see the full set of defaults.
                if (sourceOwnership == NeoValueOwnership.Session && ReadsWithoutCapture
                    && (scriptWriteBatch == null || ReferenceEquals(scriptWriteBatch, plan.HeldBy))
                    && footprintPins.TryGetValue(rootId, out var pins)
                    && pins.Count + plan.Rows.Count < ids.Count)
                {
                    var candidates = RentIdSet();
                    try
                    {
                        candidates.UnionWith(pins);
                        foreach (var pair in plan.Rows)
                        {
                            if (pair.Key.ownership != sourceOwnership || pair.Value == null)
                                continue;
                            if (ids.Contains(pair.Key.id))
                                candidates.Add(pair.Key.id);
                            if (pair.Value.containerId is { } listId && ids.Contains(listId))
                                candidates.Add(listId);
                        }
                        foreach (string id in candidates)
                            Consider(id);
                    }
                    finally
                    {
                        ReturnIdSet(candidates);
                    }
                }
                else
                {
                    foreach (string id in ids)
                        Consider(id);
                }
            }

            void Consider(string id)
            {
                bool written = plan.TryGetWritable(sourceOwnership, id, out _);
                if ((written || MembershipMaps(sourceOwnership).byContainer.ContainsKey(id) || plan.StagesMembersOf(id))
                    && TryInferMemberForValueId(id, out Member? member)
                    && ChildOwnership(member, targetOwnership) == targetOwnership)
                {
                    if (written)
                        (found ??= new()).Add((id, member, null));
                    else if (member is ListMember list && IsUnorderedList(list)
                        && TryResolveCollectionEntryMember(list) is Member entry
                        && ChildOwnership(entry, targetOwnership) == targetOwnership)
                        AddEntries(id, entry);
                }
            }

            void AddEntries(string listId, Member entry)
            {
                var entries = new HashSet<string>(EnumerateContainerMemberValueIds(sourceOwnership, listId));
                entries.UnionWith(plan.ContainerCandidates(listId));
                foreach (string id in entries)
                    if (plan.TryGetWritable(sourceOwnership, id, out MemberValue? row) && row.containerId == listId)
                        (found ??= new()).Add((id, entry, listId));
            }

            if (nestedReplayRootsByOwner.TryGetValue(rootId, out var nested))
                foreach (string id in nested)
                    found = WrittenVirtualOverlays(plan, sourceOwnership, targetOwnership, id, found);
            return found;
        }

        /// <summary>The partition of an overlay that <see cref="WrittenVirtualOverlays"/> found, as <see cref="ConstructedMapKey"/> resolves it.</summary>
        private string? OverlayMapKey((string valueId, Member member, string? listId) overlay, string rootId, Dictionary<string, string?> known) =>
            overlay.listId is { } listId
                ? ResolveCreatedValueMapKey(overlay.member, ConstructedMapKey(listId, rootId, known), listId)
                : ConstructedMapKey(overlay.valueId, rootId, known);

        private bool OwnedValueGraphCollidesWithOwnership(
            NeoValueOwnership sourceOwnership,
            NeoValueOwnership targetOwnership,
            string valueId,
            Member? sourceMember,
            HashSet<string> visited)
        {
            if (!visited.Add(valueId))
                return false;
            // A declared storage boundary may already point at an independent
            // destination row. Only rows actually moving out of the source
            // store can collide during adoption.
            bool writable = TryGetWritableValue(sourceOwnership, valueId, out MemberValue? _);
            if (!writable)
                return false;
            if (HasDestinationConflict(targetOwnership, valueId, visited))
                return true;
            if (!TryGetValue(
                    sourceOwnership,
                    valueId,
                    out MemberValue? sourceRow))
            {
                return false;
            }
            foreach (var child in EnumerateOwnedChildLinks(sourceRow!, sourceMember))
            {
                NeoValueOwnership childTarget = ChildOwnership(child.member, targetOwnership);
                if (childTarget != targetOwnership)
                    continue;
                if (OwnedValueGraphCollidesWithOwnership(
                    sourceOwnership,
                    targetOwnership,
                    child.valueId,
                    child.member,
                    visited))
                {
                    return true;
                }
            }
            if (sourceMember is ListMember list
                && IsUnorderedList(list)
                && TryResolveCollectionEntryMember(sourceMember)
                    is Member entryMember
                && ChildOwnership(entryMember, targetOwnership)
                    == targetOwnership)
            {
                foreach (string memberId in EnumerateContainerMemberValueIds(
                    sourceOwnership,
                    valueId))
                {
                    if (OwnedValueGraphCollidesWithOwnership(
                        sourceOwnership,
                        targetOwnership,
                        memberId,
                        entryMember,
                        visited))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private string CloneValueGraphToOwnership(
            NeoWritePlan plan,
            NeoValueOwnership targetOwnership,
            string sourceValueId,
            Dictionary<string, string> remappedIds,
            Member? sourceMember = null)
        {
            if (remappedIds.TryGetValue(sourceValueId, out var existingId))
                return existingId;
            MemberValue? pendingRow = plan.HeldBy is { } held && plan.TryGetOwnership(sourceValueId, out NeoValueOwnership pendingOwnership)
                ? held.PendingRow(pendingOwnership, sourceValueId)
                : null;
            if ((pendingRow ?? plan.Resolve(sourceValueId)) is not { } sourceRow)
            {
                return sourceValueId;
            }

            var clone = CloneValueRow(sourceRow);
            // Stable-id overlay: the copy keeps the authored id (it shadows that
            // id in the target store), never a fresh GUID.
            clone.id = sourceRow.id;
            remappedIds[sourceValueId] = clone.id;
            // P127 §1.3: a box's payload owns rows as a field of its held
            // type; a held comparer or new object() owns none.
            bool ownsPayloadRows = true;
            if (sourceRow.valueType is not null)
                ownsPayloadRows = (sourceMember = TypeRules.PayloadMemberOf(sourceMember, sourceRow)) is not null;

            switch (ownsPayloadRows ? clone : null)
            {
                case ObjectMemberValue obj when obj.value is not null:
                    {
                        var remapped = new Dictionary<string, string>();
                        Member? keyMember = TryResolveDictionaryKeyMember(sourceMember, sourceRow);
                        foreach (var pair in obj.value)
                        {
                            string key = keyMember is null ? pair.Key
                                : CloneValueGraphToOwnership(plan, targetOwnership, pair.Key, remappedIds, keyMember);
                            Member? childMember = TryResolveOwnedChildMember(sourceRow, sourceMember, pair.Key);
                            EnsureClonedPartitionLoaded(plan, childMember, sourceValueId);
                            remapped[key] = childMember is not null && plan.TryGet(pair.Value, out MemberValue? _)
                                ? CloneValueGraphToOwnership(plan, targetOwnership, pair.Value, remappedIds, childMember)
                                : pair.Value;
                        }
                        obj.value = remapped;
                        if (sourceRow is ObjectMemberValue sourceObject
                            && obj.constructorArgs is not null)
                        {
                            foreach (var link in
                                EnumerateConstructorSettledAggregateLinks(sourceObject, sourceMember))
                            {
                                if (!plan.TryGet(link.valueId, out MemberValue? _))
                                    continue;
                                string clonedChildId = CloneValueGraphToOwnership(
                                    plan,
                                    targetOwnership,
                                    link.valueId,
                                    remappedIds,
                                    link.member);
                                obj.constructorArgs[link.parameterId] =
                                    new JValue(clonedChildId);
                            }
                        }
                        break;
                    }
                case ArrayMemberValue arr when arr.value is not null:
                    {
                        if (sourceMember is LookupMember)
                        {
                            break;
                        }
                        // A tuple's elements each have their own member.
                        var tuple = sourceMember as TupleMember;
                        Member? entryMember = tuple is null ? TryResolveCollectionEntryMember(sourceMember) : null;
                        var remapped = new string[arr.value.Length];
                        for (int i = 0; i < arr.value.Length; i++)
                        {
                            string childId = arr.value[i];
                            Member? elementMember = tuple is null ? entryMember : TryResolveTupleElementMember(tuple, sourceRow, i);
                            remapped[i] = elementMember is not null && plan.TryGet(childId, out MemberValue? _)
                                ? CloneValueGraphToOwnership(plan, targetOwnership, childId, remappedIds, elementMember)
                                : childId;
                        }
                        arr.value = remapped;
                        break;
                    }
            }
            // P127 §9.5: an authored comparer's row is the collection's own.
            if (OwnedComparerValueId(sourceRow) is string comparerId && plan.TryGet(comparerId, out MemberValue? _))
            {
                clone.comparer = new NeoCollectionComparer
                {
                    kind = NeoCollectionComparerKind.Value,
                    valueId = CloneValueGraphToOwnership(
                        plan,
                        targetOwnership,
                        comparerId,
                        remappedIds,
                        NeoTypeBindingViews.ComparerSlotMember),
                };
            }

            if (clone is ObjectMemberValue
                && plan.TryGetOwnership(sourceValueId, out NeoValueOwnership sourceOwnership)
                && WrittenVirtualOverlays(plan, sourceOwnership, targetOwnership, sourceValueId) is { } overlays)
                foreach (var overlay in overlays)
                    CloneValueGraphToOwnership(plan, targetOwnership, overlay.valueId, remappedIds, overlay.member);

            plan.Set(targetOwnership, clone);
            return clone.id;
        }

        internal OwnedChildLinks EnumerateOwnedChildLinks(
            MemberValue row,
            Member? sourceMember) =>
            new(this, row, sourceMember);

        /// <summary>
        /// A row's owned child links: an object's fields, then its settled
        /// aggregate arguments; an array's entries; then an authored
        /// comparer's row (P127 §9.5). A box's payload links as a field of its
        /// held type (§1.3). A struct, so a graph walk allocates nothing per
        /// row it visits.
        /// </summary>
        internal readonly struct OwnedChildLinks : IEnumerable<(string valueId, Member? member)>
        {
            private readonly NeoClient client;
            private readonly MemberValue row;
            private readonly Member? sourceMember;

            private readonly bool storedOnly;

            internal OwnedChildLinks(NeoClient client, MemberValue row, Member? sourceMember, bool storedOnly = false)
            {
                this.client = client;
                this.row = row;
                this.sourceMember = sourceMember;
                this.storedOnly = storedOnly;
            }

            public Enumerator GetEnumerator() => new(client, row, sourceMember, storedOnly);

            IEnumerator<(string valueId, Member? member)> IEnumerable<(string valueId, Member? member)>.GetEnumerator() =>
                GetEnumerator();

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

            internal struct Enumerator : IEnumerator<(string valueId, Member? member)>
            {
                private const int FieldsStage = 0;
                private const int AggregatesStage = 1;
                private const int EntriesStage = 2;
                private const int ComparerStage = 3;
                private const int DoneStage = 4;

                private readonly NeoClient client;
                private readonly MemberValue row;
                private readonly Member? sourceMember;
                private int stage;
                private ObjectMemberValue.StoredFields fields;
                private readonly Member? keyMember;
                private bool pendingEntry;
                private SettledAggregateParameter[]? parameters;
                private Member? entryMember;
                private int index;
                private (string valueId, Member? member) current;

                internal Enumerator(NeoClient client, MemberValue row, Member? sourceMember, bool storedOnly)
                {
                    this.client = client;
                    this.row = row;
                    fields = default;
                    keyMember = null;
                    pendingEntry = false;
                    parameters = null;
                    entryMember = null;
                    index = 0;
                    current = default;
                    // A box's payload stores as a field of its held type.
                    if (row.valueType is not null
                        && (sourceMember = client.TypeRules.PayloadMemberOf(sourceMember, row)) is null)
                    {
                        this.sourceMember = null;
                        stage = ComparerStage;
                        return;
                    }
                    this.sourceMember = sourceMember;
                    if (row is ObjectMemberValue obj)
                    {
                        if (obj.HasPayload)
                        {
                            keyMember = client.TryResolveDictionaryKeyMember(sourceMember, row);
                            fields = new ObjectMemberValue.StoredFields(obj, expand: !storedOnly);
                            stage = FieldsStage;
                        }
                        else
                        {
                            stage = AggregatesStage;
                        }
                    }
                    else
                    {
                        // A leaf row links nothing.
                        stage = row is ArrayMemberValue { value: not null } ? EntriesStage : ComparerStage;
                    }
                }

                public readonly (string valueId, Member? member) Current => current;

                // A duplicate child id alone does not identify the conflicting slots.
                internal readonly string? CurrentFieldKey => stage == FieldsStage ? fields.Current.Key : null;
                internal readonly int? CurrentEntryIndex => stage == EntriesStage ? index - 1 : null;

                readonly object IEnumerator.Current => current;

                public bool MoveNext()
                {
                    while (true)
                    {
                        switch (stage)
                        {
                            case FieldsStage:
                                while (pendingEntry || fields.MoveNext())
                                {
                                    KeyValuePair<string, string> pair = fields.Current;
                                    if (keyMember is not null && !pendingEntry)
                                    {
                                        pendingEntry = true;
                                        current = (pair.Key, keyMember);
                                        return true;
                                    }
                                    pendingEntry = false;
                                    if (pair.Value is null)
                                        continue;
                                    Member? childMember = client.TryResolveOwnedChildMember(row, sourceMember, pair.Key);
                                    if (childMember is not null)
                                    {
                                        current = (pair.Value, childMember);
                                        return true;
                                    }
                                }
                                stage = AggregatesStage;
                                continue;
                            case AggregatesStage:
                                var obj = (ObjectMemberValue)row;
                                if (parameters is null)
                                {
                                    // Most rows have no settling constructor.
                                    if (client.SettledAggregateConstructor(obj) is not { } constructor)
                                    {
                                        stage = ComparerStage;
                                        continue;
                                    }
                                    parameters = client.SettledAggregateParameters(constructor);
                                }
                                while (index < parameters.Length)
                                {
                                    if (client.TryGetSettledAggregateLink(
                                            obj, sourceMember, includeMaterializedChildren: false, parameters[index++],
                                            out string? childValueId, out Member? member))
                                    {
                                        current = (childValueId, member);
                                        return true;
                                    }
                                }
                                stage = ComparerStage;
                                continue;
                            case EntriesStage:
                                string[] entries = ((ArrayMemberValue)row).value!;
                                if (sourceMember is TupleMember tuple)
                                {
                                    if (index >= entries.Length)
                                    {
                                        stage = ComparerStage;
                                        continue;
                                    }
                                    Member child = client.TryResolveTupleElementMember(tuple, row, index)
                                        ?? throw new InvalidOperationException($"Tuple '{tuple.name}' element {index + 1} has no member descriptor.");
                                    current = (entries[index++], child);
                                    return true;
                                }
                                if (index == 0)
                                {
                                    entryMember = sourceMember is LookupMember
                                        ? null
                                        : client.TryResolveCollectionEntryMember(sourceMember);
                                }
                                if (entryMember is null || index >= entries.Length)
                                {
                                    stage = ComparerStage;
                                    continue;
                                }
                                current = (entries[index++], entryMember);
                                return true;
                            case ComparerStage:
                                stage = DoneStage;
                                if (OwnedComparerValueId(row) is not string comparer)
                                    return false;
                                current = (comparer, NeoTypeBindingViews.ComparerSlotMember);
                                return true;
                            default:
                                return false;
                        }
                    }
                }

                public readonly void Reset() => throw new System.NotSupportedException();

                public readonly void Dispose()
                {
                }
            }
        }

        internal Member? TryResolveTupleElementMember(TupleMember tuple, MemberValue? row, int index) =>
            TryResolveTupleElementMember(tuple, NeoTypeSources.EntryStamp(this, row, tuple), row is null, index);

        /// <summary>
        /// A tuple's element member in the bindings <paramref name="stamp"/>
        /// closes, such as those of the collection a tuple not yet stored is
        /// probed against.
        /// </summary>
        internal Member? TryResolveTupleElementMember(
            TupleMember tuple,
            IReadOnlyDictionary<string, TypeBinding>? stamp,
            bool readsDeclarationDefault,
            int index)
        {
            if ((uint)index >= (uint)tuple.elementMemberIds.Length)
                return null;
            if (!TryGetMember(tuple.elementMemberIds[index], out Member? member))
                return null;
            return NeoGenericResolution.SubstituteEntryMember(
                this,
                member,
                NeoGenericResolution.CollectionEntryEnv(this, tuple, stamp, readsDeclarationDefault));
        }

        internal Member? TryResolveOwnedChildMember(
            MemberValue row,
            Member? sourceMember,
            string key,
            Dictionary<MemberValue, IReadOnlyDictionary<string, NeoGenericEnvEntry>>? environments = null,
            Member? declaredMember = null)
        {
            if (sourceMember is DictionaryMember dictionary)
            {
                return TryResolveCollectionEntryMember(dictionary, row);
            }

            string? classId = (row as ObjectMemberValue)?.classId;
            if (string.IsNullOrEmpty(classId) && sourceMember is ClassMember classMember)
            {
                classId = classMember.DeclaredClassId;
            }
            if (string.IsNullOrEmpty(classId))
                return null;
            Member? childMember = declaredMember;
            if (childMember is null && !TryResolveMergedSchemaMember(classId!, key, out childMember))
            {
                return null;
            }
            return ResolveOwnedMemberType(row, sourceMember, classId!, childMember, environments);
        }

        private Member ResolveOwnedMemberType(
            MemberValue row, Member? sourceMember, string classId, Member member,
            Dictionary<MemberValue, IReadOnlyDictionary<string, NeoGenericEnvEntry>>? environments = null)
        {
            bool readsOwnerParams = NeoGenericResolution.ReadsOwnerParams(this, member);
            if (!NeedsOwnedMemberContext(member) && !readsOwnerParams)
                return member;
            NeoClassNode node = ResolveClassNode(classId);
            return node.ResolveClosedOwnedMember(this, member)
                ?? node.ResolvePlacedMember(this, row, sourceMember, member, readsOwnerParams, environments);
        }

        /// <summary>
        /// The generic environment a child of <paramref name="row"/> resolves
        /// in under <paramref name="member"/>, as the server walk's
        /// <c>genericEnv</c>: a class instance's, closed by its slot's
        /// arguments and its stamp; a collection's or tuple's stamp; empty for
        /// a box, whose payload is a closed type.
        /// </summary>
        internal IReadOnlyDictionary<string, NeoGenericEnvEntry> ChildGenericEnvironment(MemberValue? row, Member? member)
        {
            if (row is null || row.valueType is not null)
                return NeoGenericResolution.EmptyEnv;
            if (member is ListMember or DictionaryMember or TupleMember)
                return NeoGenericResolution.SlotRowEnv(this, member, member.ownerEnvironment, row.genericBindings);
            string? classId = (row as ObjectMemberValue)?.classId;
            if (string.IsNullOrEmpty(classId) && member is ClassMember classMember)
                classId = classMember.DeclaredClassId;
            return string.IsNullOrEmpty(classId)
                ? NeoGenericResolution.EmptyEnv
                : InstanceEnvironment(row, member, classId!);
        }

        /// <summary>A class instance's environment: its <see cref="NeoGenericResolution.SlotRowEnv"/> in its slot.</summary>
        private IReadOnlyDictionary<string, NeoGenericEnvEntry> InstanceEnvironment(
            MemberValue row, Member? sourceMember, string classId) =>
            NeoGenericResolution.SlotRowEnv(this, sourceMember, sourceMember?.ownerEnvironment, row.genericBindings, classId);

        internal static bool NeedsOwnedMemberContext(Member member)
        {
            if (member is ClassMember { TypeArguments: { } arguments })
                foreach (var argument in arguments.Values)
                    if (argument.IsOpen)
                        return true;
            return member is GenericMember;
        }

        internal Member? TryResolveDictionaryKeyMember(Member? collectionMember, MemberValue? row = null)
        {
            if (collectionMember is not DictionaryMember && row?.valueType is not null)
                collectionMember = TypeRules.PayloadMemberOf(collectionMember, row);
            if (collectionMember is not DictionaryMember { KeyKind: NeoDictionaryKeyKind.Value } dictionary)
                return null;
            if (dictionary.keyMemberId is not string id || !TryGetMember(id, out Member? key))
                throw new InvalidOperationException($"Dictionary '{dictionary.id}' references missing key member '{dictionary.keyMemberId}'.");
            return ResolveCollectionChild(dictionary, row, key);
        }

        // The reverse index admits both halves of a dictionary. A text slot
        // matching an id is only a candidate, unless it also names a value.
        private Member? IndexedCollectionChild(Member? collection, MemberValue row, string childId)
        {
            if (row is ObjectMemberValue { value: { } pairs } && pairs.ContainsKey(childId))
            {
                if (TryResolveDictionaryKeyMember(collection, row) is { } key)
                    return key;
                if (!pairs.ContainsValue(childId))
                    return null;
            }
            return TryResolveCollectionEntryMember(collection, row);
        }

        internal Member? TryResolveCollectionEntryMember(Member? collectionMember, MemberValue? row = null)
        {
            // A collection boxed into an object slot takes its box's shape (§1.3).
            if (collectionMember is not (ListMember or DictionaryMember) && row?.valueType is not null)
                collectionMember = TypeRules.PayloadMemberOf(collectionMember, row);
            string? entryMemberId = collectionMember switch
            {
                ListMember list => list.entryMemberId,
                DictionaryMember dictionary => dictionary.entryMemberId,
                _ => null,
            };
            if (string.IsNullOrEmpty(entryMemberId) || !TryGetMember(entryMemberId!, out Member? entryMember))
                return null;
            return ResolveCollectionChild(collectionMember!, row, entryMember);
        }

        private Member ResolveCollectionChild(Member collectionMember, MemberValue? row, Member entryMember)
        {
            if (!NeedsOwnedMemberContext(entryMember) && !NeoGenericResolution.ReadsOwnerParams(this, entryMember))
                return entryMember;
            return NeoGenericResolution.SubstituteEntryMember(
                this,
                entryMember,
                NeoGenericResolution.CollectionEntryEnv(this, collectionMember!, row, readsDeclarationDefault: false));
        }

        private bool TryResolveMergedSchemaMember(
            string classId,
            string key,
            [NotNullWhen(true)] out Member? member)
        {
            MergedSchemaEntry? entry = ResolveClassNode(classId).SurfaceMember(key);
            if (entry is null)
            {
                member = null;
                return false;
            }
            return TryGetMember(entry.memberId, out member);
        }

        private bool TryResolveRecordedConstructorSettlement(
            NeoGeneratedTypesSupport.NeoResolvedConstructorLink link,
            string parameterName,
            [NotNullWhen(true)] out MergedSchemaEntry? settled)
        {
            settled = null;
            ConstructorRecord? constructor = link.record;
            if (constructor is null)
                return false;
            string classId = constructor.classId;

            foreach (MergedSchemaEntry entry in ResolveInstanceSurfaceSchema(classId))
            {
                if (!TryGetMember(entry.memberId, out Member? member))
                    continue;
                string? initializerCode = MemberValueFactory.InitializerOf(member)?.code;
                if (initializerCode?.Trim() != parameterName)
                    continue;
                settled = entry;
                return true;
            }

            if (!data.classes.TryGetValue(classId, out NeoSchemaClass? schemaClass)
                || string.IsNullOrEmpty(schemaClass.extendsClassId)
                || !data.classes.TryGetValue(
                    schemaClass.extendsClassId!,
                    out NeoSchemaClass? baseClass))
            {
                return false;
            }

            foreach (ConstructorBaseInitializerField field in
                constructor.baseInitializerFields
                    ?? System.Array.Empty<ConstructorBaseInitializerField>())
            {
                if (field.code?.Trim() != parameterName)
                    continue;
                foreach (var entry in ResolveInstanceSurfaceSchema(baseClass.id))
                {
                    if (entry.schemaKey != field.name)
                        continue;
                    settled = entry;
                    return true;
                }
            }

            ConstructorRecord? baseConstructor = link.baseLink?.record;
            if (baseConstructor is null)
            {
                return false;
            }
            ConstructorBaseArgument[] baseArguments =
                constructor.baseArguments ?? System.Array.Empty<ConstructorBaseArgument>();
            for (int index = 0; index < baseArguments.Length; index++)
            {
                ConstructorBaseArgument argument = baseArguments[index];
                if (argument.code?.Trim() != parameterName)
                    continue;
                if (index >= link.baseArgumentTargets.Length)
                    return false;
                int targetIndex = link.baseArgumentTargets[index];
                if (targetIndex < 0
                    || targetIndex >= baseConstructor.argumentTypes.Length)
                {
                    return false;
                }
                return TryResolveRecordedConstructorSettlement(
                    link.baseLink!,
                    baseConstructor.argumentTypes[targetIndex].name,
                    out settled);
            }
            return false;
        }

        private bool TryGetConstructorSettledAggregateChildValueId(
            ObjectMemberValue parent,
            string schemaKey,
            [NotNullWhen(true)] out string? childValueId)
        {
            childValueId = null;
            if (SettledAggregateConstructor(parent) is not { } constructor)
                return false;
            // A loop, not the link enumerator: this runs on every child row read.
            SettledAggregateParameter[] parameters = SettledAggregateParameters(constructor);
            for (int index = 0; index < parameters.Length; index++)
            {
                if (parameters[index].schemaKey == schemaKey
                    && TryGetSettledAggregateLink(
                        parent, sourceMember: null, includeMaterializedChildren: false,
                        parameters[index], out childValueId, out _))
                    return true;
            }
            return false;
        }

        private IEnumerable<(
            string parameterId,
            string schemaKey,
            string valueId,
            Member member)> EnumerateConstructorSettledAggregateLinks(
                ObjectMemberValue parent,
                Member? sourceMember = null,
                bool includeMaterializedChildren = false) =>
            // Most rows have no settling constructor; they skip the iterator.
            SettledAggregateConstructor(parent) is { } constructor
                ? SettledAggregateLinks(parent, constructor, sourceMember, includeMaterializedChildren)
                : System.Array.Empty<(string, string, string, Member)>();

        private IEnumerable<(
            string parameterId,
            string schemaKey,
            string valueId,
            Member member)> SettledAggregateLinks(
                ObjectMemberValue parent,
                ConstructorRecord constructor,
                Member? sourceMember,
                bool includeMaterializedChildren)
        {
            foreach (SettledAggregateParameter parameter in SettledAggregateParameters(constructor))
            {
                if (TryGetSettledAggregateLink(
                        parent, sourceMember, includeMaterializedChildren, parameter,
                        out string? childValueId, out Member? member))
                {
                    yield return (
                        parameter.parameterId,
                        parameter.schemaKey,
                        childValueId,
                        member);
                }
            }
        }

        /// <summary>The constructor that settled <paramref name="parent"/>'s aggregates, when it recorded one for its own class.</summary>
        private ConstructorRecord? SettledAggregateConstructor(ObjectMemberValue parent)
        {
            if (parent.constructorArgs is null
                || parent.instanceConstructorId is not string constructorId
                || !data.constructors.TryGetValue(
                    constructorId,
                    out ConstructorRecord? constructor)
                || string.IsNullOrEmpty(parent.classId)
                || constructor.classId != parent.classId)
            {
                return null;
            }
            return constructor;
        }

        private bool TryGetSettledAggregateLink(
            ObjectMemberValue parent,
            Member? sourceMember,
            bool includeMaterializedChildren,
            SettledAggregateParameter parameter,
            [NotNullWhen(true)] out string? childValueId,
            [NotNullWhen(true)] out Member? member,
            string? requiredChildId = null)
        {
            childValueId = null;
            member = null;
            if (!includeMaterializedChildren
                && parent.HasField(parameter.schemaKey))
            {
                return false;
            }
            if (!parent.constructorArgs!.TryGetValue(parameter.parameterId, out JToken? token)
                || token?.Type != JTokenType.String)
            {
                return false;
            }
            childValueId = token.Value<string>();
            if (requiredChildId is not null && childValueId != requiredChildId)
                return false;
            member = ResolveOwnedMemberType(parent, sourceMember, parent.classId!, parameter.member);
            // Only a class value stays the argument's row. A collection or tuple field holds a copy.
            if (string.IsNullOrWhiteSpace(childValueId) || member is not ClassMember)
            {
                childValueId = null;
                member = null;
                return false;
            }
            return true;
        }

        private readonly struct SettledAggregateParameter
        {
            internal readonly string parameterId;
            internal readonly string schemaKey;
            internal readonly Member member;

            internal SettledAggregateParameter(string parameterId, string schemaKey, Member member)
            {
                this.parameterId = parameterId;
                this.schemaKey = schemaKey;
                this.member = member;
            }
        }

        // The constructor's parameters that settle a stored member, a function
        // of the schema alone: every read of a collapse-stamped row asks.
        private readonly Dictionary<ConstructorRecord, SettledAggregateParameter[]> settledAggregateParameters = new();

        private SettledAggregateParameter[] SettledAggregateParameters(ConstructorRecord constructor)
        {
            if (settledAggregateParameters.TryGetValue(constructor, out SettledAggregateParameter[]? cached))
                return cached;
            NeoGeneratedTypesSupport.NeoResolvedConstructorLink constructorLink =
                NeoGeneratedTypesSupport.ResolveConstructorLink(
                    this,
                    constructor,
                    new HashSet<string>());
            var parameters = new List<SettledAggregateParameter>();
            for (int index = 0; index < constructor.argumentTypes.Length; index++)
            {
                if (TryResolveRecordedConstructorSettlement(
                        constructorLink,
                        constructor.argumentTypes[index].name,
                        out MergedSchemaEntry? schemaEntry)
                    && TryGetMember(schemaEntry.memberId, out Member? member))
                {
                    parameters.Add(new SettledAggregateParameter(
                        ConstructorParameterId(constructor, index),
                        schemaEntry.schemaKey,
                        member));
                }
            }
            SettledAggregateParameter[] resolved = parameters.ToArray();
            settledAggregateParameters.Add(constructor, resolved);
            return resolved;
        }

        /// <summary>Whether <paramref name="parent"/>'s constructor stored the argument <paramref name="childValueId"/> in a field.</summary>
        private bool SettlesConstructorAggregate(ObjectMemberValue parent, string childValueId)
        {
            if (SettledAggregateConstructor(parent) is not { } constructor)
                return false;
            foreach (var parameter in SettledAggregateParameters(constructor))
            {
                if (parent.constructorArgs!.TryGetValue(parameter.parameterId, out JToken? token)
                    && ConstructorArgumentRowId(token) == childValueId)
                    return true;
            }
            return false;
        }

        private bool TryResolveConstructorSettledAggregateMember(
            ObjectMemberValue parent,
            string childValueId,
            Member? sourceMember,
            [NotNullWhen(true)] out Member? member)
        {
            member = null;
            if (string.IsNullOrEmpty(parent.instanceConstructorId)
                || SettledAggregateConstructor(parent) is not { } constructor)
                return false;
            // Only close the member type for a link to the requested child.
            foreach (var parameter in SettledAggregateParameters(constructor))
            {
                if (TryGetSettledAggregateLink(
                        parent, sourceMember, includeMaterializedChildren: false,
                        parameter, out _, out member, childValueId))
                    return true;
            }
            return false;
        }

        internal MemberValue? ResolveClassChildRow(
            ObjectMemberValue row,
            string schemaKey,
            NeoValueOwnership? ownership = null)
        {
            string? childId = ClassChildValueId(row, schemaKey);
            if (childId is null)
                return null;
            if (OpensPartition(schemaKey) && row.classId is { } classId
                && ResolveInstanceSurfaceMember(classId, schemaKey)?.member is { } member)
                EnsureMemberPartitionLoaded(member, row.id);
            if (ownership == NeoValueOwnership.Session)
                return TryGetWritableShadowSource(NeoValueOwnership.Session, childId, out MemberValue? shadowSource) ? shadowSource : null;
            if (ownership is NeoValueOwnership scope)
                return TryGetValue(scope, childId, out MemberValue? child) ? child : null;
            return ResolveValueRow(childId);
        }

        /// <summary>
        /// <see cref="ResolveClassChildRow"/> for a clone that reads every key
        /// of one stored class row in turn. A key the row omits is answered by
        /// a replay in progress or by the row's own expansion, and a row with
        /// neither is asked to expand again for each such key, which costs a
        /// placement inference every time. <paramref name="bare"/> remembers
        /// that the row had neither for the previous key. It holds only while
        /// nothing else runs: the caller must do no work between a call that
        /// returns null and the next call for the same row.
        /// </summary>
        internal MemberValue? ResolveClonedClassChildRow(
            ObjectMemberValue row,
            string schemaKey,
            ref bool bare)
        {
            if (bare)
            {
                string? storedId = row.StoredFieldId(schemaKey);
                if (string.IsNullOrWhiteSpace(storedId)
                    && !TryGetConstructorSettledAggregateChildValueId(row, schemaKey, out _))
                {
                    if (VerifiesReplayShortcuts && ResolveClassChildRow(row, schemaKey) is not null)
                    {
                        throw new System.InvalidOperationException(
                            $"Class row '{row.id}' gained a child at '{schemaKey}' while a clone read its keys.");
                    }
                    return null;
                }
            }
            MemberValue? child = ResolveClassChildRow(row, schemaKey);
            bare = child is null && HasNoVirtualClassChildren(row.id);
            return child;
        }

        /// <summary>Whether no replay in progress and no installed expansion answers any key of a class row.</summary>
        private bool HasNoVirtualClassChildren(string id)
        {
            // A candidate replay prepares its roots by rules of its own.
            if (candidateReplay is not null)
                return false;
            for (var graph = replayDefaultGraph; graph is not null; graph = graph.Parent)
            {
                if (graph.Holds(id))
                    return false;
            }
            return !TryResolveVirtualClassChildren(id, out _) && !TryVirtualValue(id, out _);
        }

        /// <summary>The id of the row <paramref name="row"/> holds at <paramref name="schemaKey"/>, stored, settled or virtual.</summary>
        private string? ClassChildValueId(ObjectMemberValue row, string schemaKey)
        {
            string? childId = row.StoredFieldId(schemaKey);
            if (string.IsNullOrWhiteSpace(childId)
                && !TryGetConstructorSettledAggregateChildValueId(
                    row,
                    schemaKey,
                    out childId))
            {
                TryGetVirtualClassChildValueId(row.id, schemaKey, out childId);
            }
            return string.IsNullOrWhiteSpace(childId) ? null : childId;
        }

        // Shared by graph walks and lazy sequence reads. Bound both the size
        // and count retained when many sequences retire together.
        private readonly Stack<HashSet<string>> idSetPool = new();

        internal HashSet<string> RentIdSet() => idSetPool.Count != 0 ? idSetPool.Pop() : new HashSet<string>();

        // The walks' pending queues, pooled the same way.
        private readonly Stack<Queue<string>> idQueuePool = new();

        private Queue<string> RentIdQueue() => idQueuePool.Count != 0 ? idQueuePool.Pop() : new Queue<string>();

        private void ReturnIdQueue(Queue<string> queue)
        {
            queue.Clear();
            idQueuePool.Push(queue);
        }

        // The removal walks' found ids, pooled the same way.
        private readonly Stack<List<string>> idListPool = new();

        internal List<string> RentIdList() => idListPool.Count != 0 ? idListPool.Pop() : new List<string>();

        internal void ReturnIdList(List<string> list)
        {
            if (list.Count > 64)
                return;
            list.Clear();
            idListPool.Push(list);
        }

        internal void ReturnIdSet(HashSet<string> set)
        {
            if (set.Count > 64 || idSetPool.Count >= 16)
                return;
            set.Clear();
            idSetPool.Push(set);
        }

        // Write plans' staged parent indexes, pooled the same way.
        private readonly Stack<Dictionary<string, object>> parentIndexPool = new();

        internal Dictionary<string, object> RentParentIndex() =>
            parentIndexPool.Count != 0 ? parentIndexPool.Pop() : new Dictionary<string, object>(System.StringComparer.Ordinal);

        internal void ReturnParentIndex(Dictionary<string, object> index)
        {
            if (index.Count > 64)
                return;
            index.Clear();
            parentIndexPool.Push(index);
        }

        internal bool TryInferMemberForValueId(
            string valueId,
            [NotNullWhen(true)] out Member? member,
            NeoValueOwnership? ownership = null) =>
            TryInferDirectMemberForValueId(valueId, out member)
            || TryInferMemberForValueId(valueId, null, out member, ownership);

        private bool TryInferMemberForValueId(
            string valueId,
            MemberInferenceWalk? ancestors,
            [NotNullWhen(true)] out Member? member,
            NeoValueOwnership? ownership)
        {
            // A direct slot or a field settled without consulting its owner
            // never recurses. Start the cycle guard at the first parent walk.
            MemberInferenceWalk? walk = ancestors;
            MemberInferenceWalk Visiting()
            {
                if (walk is null)
                {
                    walk = inferenceWalkPool.Count != 0 ? inferenceWalkPool.Pop() : new MemberInferenceWalk();
                    walk.Open(valueId);
                }
                return walk;
            }

            member = null;
            if (ancestors is not null && !ancestors.Enter(valueId, out member))
                return member is not null;
            try
            {
                if (ancestors is not null && TryInferDirectMemberForValueId(valueId, out member))
                    return true;
                if (VariantGraphs.TryGetValue(valueId, out var graph))
                {
                    if (!TryGetValue(valueId, out ObjectMemberValue? row))
                        throw new InvalidOperationException($"Variant '{graph.record.id}' has no typed value graph.");
                    member = VariantGraphMember(graph.record, row);
                    return true;
                }
                if (TryResolveVirtualPlacement(valueId, out VirtualClassPlacement virtualPlacement))
                {
                    member = virtualPlacement.member;
                    return true;
                }
                if (TryReadInferenceRow(valueId, out MemberValue? containedValue)
                    && EffectiveContainer(containedValue) is { Length: > 0 } containerId
                    && TryInferMemberForValueId(containerId, Visiting(), out Member? containerMember, ownership)
                    && TryResolveCollectionEntryMember(containerMember) is Member containedMember)
                {
                    member = containedMember;
                    return true;
                }
                // An entry a held batch added is placed by its pending collection.
                // Resolving its owner can commit the batch. In that case the
                // committed row now holds the key and entry placements.
                if (scriptWriteBatch?.TryGetEntryParent(valueId, out string? pendingParent) == true
                    && pendingParent is not null
                    && TryInferMemberForValueId(pendingParent, Visiting(), out Member? pendingMember, ownership)
                    && (scriptWriteBatch?.Collection(NeoValueOwnership.Session, pendingParent)?.Row
                        ?? scriptWriteBatch?.Collection(NeoValueOwnership.Save, pendingParent)?.Row
                        ?? scriptWriteBatch?.Collection(NeoValueOwnership.User, pendingParent)?.Row
                        ?? ResolveValueRow(pendingParent)) is { } parentRow
                    && IndexedCollectionChild(pendingMember, parentRow, valueId) is Member pendingChild)
                {
                    member = pendingChild;
                    return true;
                }

                foreach (var parent in ReplayInferenceParents(valueId))
                {
                    Member? parentMember = null;
                    bool parentInferred = false;
                    Member? ParentMember()
                    {
                        if (!parentInferred)
                        {
                            parentInferred = true;
                            if (parent.Value.valueType is not null)
                                parentMember = TypeRules.PayloadMemberOf(null, parent.Value);
                            else
                                TryInferMemberForValueId(parent.Key, Visiting(), out parentMember, ownership);
                        }
                        return parentMember;
                    }
                    if (parent.Value is ObjectMemberValue obj)
                    {
                        if (obj.classId is null && obj.value?.ContainsKey(valueId) == true
                            && TryResolveDictionaryKeyMember(ParentMember(), obj) is Member keyMember)
                        {
                            member = keyMember;
                            return true;
                        }
                        if (obj.value is not null)
                            foreach (var pair in obj.value)
                            {
                                if (pair.Value != valueId)
                                    continue;
                                // A member that reads its owner's params reads them in its placement.
                                Member? child = TryResolveOwnedChildMember(obj, null, pair.Key);
                                if (child is null || NeedsOwnedMemberContext(child) || child.ownerEnvironment is not null)
                                    child = TryResolveOwnedChildMember(obj, ParentMember(), pair.Key);
                                if (child is not null)
                                {
                                    member = child;
                                    return true;
                                }
                            }
                        if (ConstructorArgsReference(obj, valueId))
                        {
                            if (SettlesConstructorAggregate(obj, valueId)
                                && (TryResolveConstructorSettledAggregateMember(obj, valueId, null, out Member? settled)
                                        && !NeedsOwnedMemberContext(settled)
                                        && settled.ownerEnvironment is null
                                    || TryResolveConstructorSettledAggregateMember(obj, valueId, ParentMember(), out settled)))
                            {
                                member = settled;
                                return true;
                            }
                            if (TryResolveConstructorReferenceMember(obj, valueId, Visiting(), out var referenced))
                            {
                                member = referenced;
                                return true;
                            }
                        }
                    }
                    else if (parent.Value is ArrayMemberValue { value: not null } tupleRow
                        && ParentMember() is TupleMember tuple
                        && TryResolveTupleElementMember(tuple, tupleRow, System.Array.IndexOf(tupleRow.value, valueId)) is Member element)
                    {
                        member = element;
                        return true;
                    }
                    else if (parent.Value is ArrayMemberValue
                        && TryResolveCollectionEntryMember(ParentMember(), parent.Value) is Member entry)
                    {
                        member = entry;
                        return true;
                    }
                }
                if (containedValue is ObjectMemberValue { classId: not null }
                    && TryResolveConstructorCollectionEntry(valueId, Visiting(), out var constructorEntry))
                {
                    member = constructorEntry;
                    return true;
                }
                // The three empty store probes would each record the same
                // id. A replay capture collects a set and a mutable-read flag.
                if (InfersWithoutWritableRows && ActiveSequenceOwners is null && getterValueReadCapture is null)
                {
                    NoteValueRead(valueId);
                    return TryRetainedRootMember(valueId, ownership, out member);
                }
                // Only its store's binding names a runtime static's row.
                foreach (NeoValueOwnership store in WritableStores)
                {
                    if (TryGetWritableValue(store, valueId, out MemberValue? _)
                        && TryFindStaticOwner(store, valueId, out member))
                    {
                        return true;
                    }
                }
                return TryRetainedRootMember(valueId, ownership, out member);
            }
            finally
            {
                if (ancestors is not null)
                    ancestors.Leave(valueId, member);
                else if (walk is not null)
                    ReturnInferenceWalk(walk);
            }
        }

        /// <summary>
        /// The rows one inference has open, which stop a cycle, and the
        /// results of those it left. Rows that name each other, such as a list
        /// and the instances constructed with it, are reachable along many
        /// paths, so each is walked once.
        /// </summary>
        private sealed class MemberInferenceWalk
        {
            // Null while the row is open, or when the walk found no member.
            private readonly Dictionary<string, Member?> visited = new();
            // Open rows that stopped a cycle, and the rows left without a member.
            private readonly HashSet<string> cycles = new();
            private readonly List<string> failed = new();

            internal int Count => visited.Count;

            internal void Open(string valueId) => visited.Add(valueId, null);

            /// <summary>Opens a row, or returns false with the result it already has.</summary>
            internal bool Enter(string valueId, out Member? member)
            {
                if (!visited.TryGetValue(valueId, out member))
                {
                    visited.Add(valueId, null);
                    return true;
                }
                if (member is null)
                    cycles.Add(valueId);
                return false;
            }

            internal void Leave(string valueId, Member? member)
            {
                visited[valueId] = member;
                if (member is null)
                {
                    failed.Add(valueId);
                    return;
                }
                // Rows that failed because this one was open can now read it.
                if (!cycles.Contains(valueId))
                    return;
                foreach (string id in failed)
                    visited.Remove(id);
                failed.Clear();
                cycles.Clear();
            }

            internal void Clear()
            {
                visited.Clear();
                cycles.Clear();
                failed.Clear();
            }
        }

        private readonly Stack<MemberInferenceWalk> inferenceWalkPool = new();

        private void ReturnInferenceWalk(MemberInferenceWalk walk)
        {
            if (walk.Count > 64 || inferenceWalkPool.Count >= 16)
                return;
            walk.Clear();
            inferenceWalkPool.Push(walk);
        }

        private bool InfersWithoutWritableRows => isInitializingVirtualInstanceValues && InfersCommittedParents
            && sessionData.values.Count == 0 && saveData.values.Count == 0 && userSource.userData.values.Count == 0
            && scriptWriteBatch is null && departedNodes.Count == 0;

        // On a new save the stored rows are already the whole overlay.
        // They win over projected defaults and virtual rows, and the common
        // pre-pass needs no value node just to inspect a container stamp.
        private bool TryReadInferenceRow(string id, [NotNullWhen(true)] out MemberValue? row)
        {
            if (InfersWithoutWritableRows && data.values.TryGetValue(id, out row))
            {
                if (VerifiesReplayShortcuts)
                {
                    if (!TryGetValue(id, out MemberValue? actual) || !ReferenceEquals(actual, row))
                        throw new System.InvalidOperationException($"Inference read the wrong authored row for '{id}'.");
                }
                else
                    NoteValueRead(id);
                return true;
            }
            return TryGetValue(id, out row);
        }

        internal bool TryInferDirectMemberForValueId(
            string valueId,
            [NotNullWhen(true)] out Member? member)
        {
            return ValueInferenceIndex.Members.TryGetValue(valueId, out member);
        }

        /// <summary>
        /// Resolves an authored value id to the nearest effective row carrying
        /// that id as <see cref="MemberValue.sourceValueId"/> in the lexical
        /// receiver's ownership graph. This is the runtime half of
        /// <c>Reference&lt;T&gt;(id: ..., withProvenance: true)</c>.
        /// </summary>
        internal bool TryResolveProvenanceReference(
            NeoValueOwnership receiverOwnership,
            string receiverValueId,
            string sourceValueId,
            [NotNullWhen(true)] out MemberValue? value,
            out NeoValueOwnership ownership)
        {
            // Resolve one effective overlay, just like TryGetValue does for an
            // evaluation context. Save and Session are independent graphs;
            // rows with the same stable id in the other overlay must neither
            // contribute parent edges nor become duplicate provenance matches.
            var rows = new List<
                (string valueId, MemberValue row, NeoValueOwnership ownership)>();
            ProjectSaveData? overlay = receiverOwnership == NeoValueOwnership.Asset
                ? null
                : GetWritableStore(receiverOwnership);
            if (overlay is not null)
            {
                foreach (var pair in overlay.values)
                {
                    if (!pair.Value.IsRemoved)
                    {
                        rows.Add((pair.Key, pair.Value, receiverOwnership));
                    }
                }
            }
            foreach (var pair in data.values)
            {
                if (overlay?.values.ContainsKey(pair.Key) == true)
                    continue;
                rows.Add((
                    pair.Key,
                    pair.Value,
                    ResolveAuthoredOwnership(pair.Key, pair.Value)));
            }
            if (!rows.Exists(entry => entry.valueId == receiverValueId))
            {
                value = null;
                ownership = receiverOwnership;
                return false;
            }

            // Match the web evaluator's structural index exactly: every row
            // id contained by another row is a parent link, as is the explicit
            // containerId used by unordered lists. Do not key these links by
            // runtime storage ownership. Untyped List/Dictionary rows inherit
            // the ownership of their surrounding Class graph and may still be
            // represented by authored asset rows in a sparse Save/Session
            // overlay. Adding ownership here would split one constructed graph
            // at those aggregate rows.
            var parents = new Dictionary<string, HashSet<string>>();
            void AddParent(string childId, string parentId)
            {
                if (!parents.TryGetValue(childId, out var values))
                {
                    values = new HashSet<string>();
                    parents[childId] = values;
                }
                values.Add(parentId);
            }
            foreach (var entry in rows)
            {
                if (!string.IsNullOrEmpty(entry.row.containerId))
                {
                    AddParent(entry.valueId, entry.row.containerId!);
                }
                switch (entry.row)
                {
                    case ObjectMemberValue obj when obj.value is not null:
                        if (obj.classId is null && TryInferMemberForValueId(entry.valueId, out Member? owner)
                            && TryResolveDictionaryKeyMember(owner, obj) is not null)
                            foreach (string keyId in obj.value.Keys)
                                AddParent(keyId, entry.valueId);
                        foreach (string childId in obj.value.Values)
                        {
                            AddParent(childId, entry.valueId);
                        }
                        break;
                    case ArrayMemberValue arr when arr.value is not null:
                        foreach (string childId in arr.value)
                        {
                            AddParent(childId, entry.valueId);
                        }
                        break;
                }
            }

            Dictionary<string, int> AncestorDistances(string start)
            {
                var distances = new Dictionary<string, int> { [start] = 0 };
                var pending = new Queue<string>();
                pending.Enqueue(start);
                while (pending.Count > 0)
                {
                    var current = pending.Dequeue();
                    int nextDistance = distances[current] + 1;
                    if (!parents.TryGetValue(current, out var currentParents))
                    {
                        continue;
                    }
                    foreach (var parent in currentParents)
                    {
                        if (distances.TryGetValue(parent, out int prior)
                            && prior <= nextDistance)
                        {
                            continue;
                        }
                        distances[parent] = nextDistance;
                        pending.Enqueue(parent);
                    }
                }
                return distances;
            }

            var receiverDistances = AncestorDistances(receiverValueId);
            int nearestDistance = int.MaxValue;
            var nearest = new List<
                (string valueId, MemberValue row, NeoValueOwnership ownership)>();
            foreach (var candidate in rows)
            {
                if (!string.Equals(
                        candidate.row.sourceValueId,
                        sourceValueId,
                        System.StringComparison.Ordinal))
                {
                    continue;
                }
                var candidateDistances = AncestorDistances(candidate.valueId);
                int distance = int.MaxValue;
                foreach (var receiverAncestor in receiverDistances)
                {
                    if (candidateDistances.TryGetValue(
                            receiverAncestor.Key,
                            out int candidateDistance))
                    {
                        distance = System.Math.Min(
                            distance,
                            receiverAncestor.Value + candidateDistance);
                    }
                }
                if (distance < nearestDistance)
                {
                    nearestDistance = distance;
                    nearest.Clear();
                    nearest.Add(candidate);
                }
                else if (distance == nearestDistance
                    && distance != int.MaxValue)
                {
                    nearest.Add(candidate);
                }
            }

            if (nearest.Count == 0)
            {
                value = null;
                ownership = receiverOwnership;
                return false;
            }
            if (nearest.Count > 1)
            {
                throw new InvalidOperationException(
                    $"Value reference '{sourceValueId}' is ambiguous within the constructed object graph.");
            }
            var selected = nearest[0];
            value = selected.row;
            ownership = selected.ownership;
            return true;
        }

        /// <param name="sharesArgumentTokens">
        /// The clone holds the row's constructor argument tokens rather than
        /// copies of them. See <see cref="CopyRowIdentity"/>.
        /// </param>
        internal static MemberValue CloneValueRow(MemberValue row, bool sharesArrayEntries = false, bool sharesArgumentTokens = false)
        {
            MemberValue clone = row switch
            {
                NullMemberValue n => new NullMemberValue { value = n.value },
                BoolMemberValue b => new BoolMemberValue { value = b.value },
                NumberMemberValue n => new NumberMemberValue { value = n.value },
                StringMemberValue s => new StringMemberValue
                {
                    value = s.value,
                    neoLocalizationMode = s.neoLocalizationMode,
                },
                ArrayMemberValue a => new ArrayMemberValue
                {
                    value = a.value == null || sharesArrayEntries ? a.value : (string[])a.value.Clone(),
                },
                ObjectMemberValue o => new ObjectMemberValue
                {
                    tileSize = o.tileSize,
                    tilePlacedAt = o.tilePlacedAt,
                    tileState = o.tileState,
                    value = o.value == null ? null : new Dictionary<string, string>(o.value),
                },
                VariantMemberValue v => new VariantMemberValue
                {
                    value = v.value == null ? null : new VariantRefValue
                    {
                        classId = v.value.classId,
                        variantId = v.value.variantId,
                        rowValueId = v.value.rowValueId,
                    },
                },
                FileMemberValue f => new FileMemberValue
                {
                    value = f.value == null ? null : new FileValue { fileId = f.value.fileId },
                },
                SpriteMemberValue s => new SpriteMemberValue
                {
                    value = s.value == null
                        ? null
                        : s.value.Copy(),
                },
                Vector2MemberValue v => new Vector2MemberValue
                {
                    value = v.value == null
                        ? null
                        : new NeoVector2Value
                        {
                            x = v.value.x,
                            y = v.value.y,
                        },
                },
                Vector3MemberValue v => new Vector3MemberValue
                {
                    value = v.value == null
                        ? null
                        : new NeoVector3Value
                        {
                            x = v.value.x,
                            y = v.value.y,
                            z = v.value.z,
                        },
                },
                ColorMemberValue c => new ColorMemberValue
                {
                    value = c.value == null
                        ? null
                        : new NeoColorValue
                        {
                            r = c.value.r,
                            g = c.value.g,
                            b = c.value.b,
                            a = c.value.a,
                        },
                },
                // A listener set is mutable, so the shadow deep-copies it:
                // a runtime `+=` on the Save/Session row must not reach the
                // authored asset row it was cloned from (P62 §3.3).
                ActionMemberValue a => new ActionMemberValue
                {
                    value = a.value?.PersistedCopy() ?? new NeoActionValue(),
                },
                // A delegate payload may carry a transient lexical capture,
                // so the shadow takes a persisted copy: only the wire union
                // (member target or closure) crosses into the Save/Session
                // row. An unbound row stays null — there is no empty value
                // in the strict NeoDelegate union.
                DelegateMemberValue d => new DelegateMemberValue
                {
                    value = d.value?.PersistedCopy(),
                },
                // A P42 '~partial' envelope is plain scalar field tokens, so
                // the shadow deep-copies them: a later field write on the
                // Save/Session row must not reach the authored envelope it
                // was cloned from.
                PartialLeafMemberValue p => new PartialLeafMemberValue
                {
                    value = p.value?.Clone(),
                },
                // A built-in value's payload (P127 §12.1), such as a held
                // comparer's, is plain tokens the shadow deep-copies.
                PayloadMemberValue p => new PayloadMemberValue
                {
                    value = (JObject?)p.value?.DeepClone(),
                },
                _ => throw new System.InvalidOperationException(
                    $"Unsupported save value row type '{NeoDiagnostic.NameOf(row)}'."),
            };
            CopyRowIdentity(row, clone, sharesArgumentTokens);
            return clone;
        }

        /// <summary>
        /// Copies everything a row carries besides its value, so a clone or a
        /// retyped row keeps the original's identity, placement and provenance.
        /// </summary>
        /// <param name="sharesArgumentTokens">
        /// The clone's argument map is its own, but it holds the row's tokens.
        /// Argument tokens are replaced in the map, never edited in place, so
        /// this is safe once nothing reads the source row again.
        /// </param>
        internal static void CopyRowIdentity(MemberValue row, MemberValue clone, bool sharesArgumentTokens = false)
        {
            clone.id = row.id;
            clone.createdAt = row.createdAt;
            clone.updatedAt = row.updatedAt;
            clone.classId = row.classId;
            clone.changeListeners = row.changeListeners?.Copy();
            clone.changeListenerEndpoints = row.changeListenerEndpoints?.Copy();
            clone.copiedChangeListeners = row.copiedChangeListeners?.Copy();
            clone.copiedListenersAdopted = row.copiedListenersAdopted;
            // containerId is immutable membership identity: a clone-on-write
            // shadow of a member row stays a member of the same container.
            clone.containerId = row.containerId;
            // mapKey is immutable partition identity: a shadow of a
            // partition-stamped row stays in the same storage partition.
            clone.mapKey = row.mapKey;
            // Authored-child provenance is immutable placement identity and
            // must survive every Save/Session clone-on-write shadow.
            clone.sourceValueId = row.sourceValueId;
            clone.constructorArgs = row.constructorArgs is null
                ? null
                : CopyConstructorArgs(row.constructorArgs, sharesArgumentTokens);
            if (row.hasInstanceConstructorId)
            {
                clone.instanceConstructorId = row.instanceConstructorId;
            }
            clone.instanceVariantId = row.instanceVariantId;
            clone.instanceVariantRowValueId = row.instanceVariantRowValueId;
            if (row.hasInstanceAppliedVariant)
            {
                clone.instanceAppliedVariantId = row.instanceAppliedVariantId;
                clone.instanceAppliedVariantRowValueId = row.instanceAppliedVariantRowValueId;
            }
            // genericBindings is immutable creation-time context
            // (specs/class-generics.md Decision 9): a shadow of a
            // stamped collection row keeps its entry-substitution stamp.
            clone.genericBindings = row.genericBindings is null
                ? null
                : new Dictionary<string, TypeBinding>(row.genericBindings);
            // P127 §1.3 and §9.5: a box's held type and a collection's
            // comparer are part of the stored value.
            clone.valueType = row.valueType;
            // P127 §12.1: a shadow keeps its id and its placement, so its
            // typeSource; a fresh-id copy is re-placed when it commits.
            clone.typeSource = row.typeSource;
            clone.comparer = CopyCollectionComparer(row.comparer);
            clone.mark = row.mark;
        }

        internal static NeoCollectionComparer? CopyCollectionComparer(NeoCollectionComparer? comparer) =>
            comparer is null
                ? null
                : new NeoCollectionComparer
                {
                    kind = comparer.kind,
                    runtimeIdentity = comparer.runtimeIdentity ?? comparer,
                    comparer = (JObject?)comparer.comparer?.DeepClone(),
                    valueId = comparer.valueId,
                };

        // Same keys, order and default comparer as the ToDictionary copy it replaces.
        internal static Dictionary<string, JToken?> CopyConstructorArgs(Dictionary<string, JToken?> arguments, bool sharesTokens)
        {
            var copy = new Dictionary<string, JToken?>(arguments.Count);
            foreach (var pair in arguments)
                copy.Add(pair.Key, sharesTokens ? pair.Value : pair.Value?.DeepClone());
            return copy;
        }

        /// <summary>
        /// Recursively deletes <paramref name="valueId"/> and every value
        /// reached by an authoritative owned edge from
        /// <see cref="ProjectSaveData.values"/>. Walks
        /// <see cref="ObjectMemberValue"/> Class/Dictionary records and
        /// <see cref="ArrayMemberValue"/> Lists. Lookup selections and
        /// other reference-style links are intentionally not followed.
        ///
        /// <para>Used by collection <c>*Writable</c> Remove operations to
        /// keep the save file lean — when a parent removes a child
        /// reference, the child's value (and any descendants it owned)
        /// becomes unreachable and shouldn't sit in the save forever.</para>
        ///
        /// <para>Only mutates <see cref="ProjectSaveData.values"/> —
        /// <see cref="ProjectData"/> (the authored asset tree) is
        /// never touched. Values that exist only in the asset tree
        /// (no save override) won't be in <c>saveData.values</c> in the
        /// first place, so the recursion safely skips them.</para>
        /// </summary>
        internal void RemoveSaveValueAndDescendants(string valueId)
        {
            RemoveWritableValueAndDescendants(NeoValueOwnership.Save, valueId);
        }

        internal void RemoveWritableValueAndDescendants(
            NeoValueOwnership ownership,
            string valueId)
        {
            Member? sourceMember = TryInferMemberForValueId(valueId, out Member? inferred)
                ? inferred
                : null;
            RemoveWritableValueAndDescendantsCore(
                ownership,
                valueId,
                sourceMember,
                new HashSet<string>(),
                removed: null,
                announceRemoval: true);
        }

        internal void RemoveWritableValueAndDescendants(
            NeoValueOwnership ownership,
            string valueId,
            Member? sourceMember)
        {
            RemoveWritableValueAndDescendantsCore(
                ownership,
                valueId,
                sourceMember,
                new HashSet<string>(),
                removed: null,
                announceRemoval: true);
        }

        /// <summary>
        /// Reclaims a NeoScript constructor allocation after the allocation
        /// tracker has proved that it neither escaped nor acquired an
        /// authoritative external owner. Unlike ordinary orphan GC, this
        /// deliberately ignores unloaded-partition reachability protection:
        /// every row in this graph was minted by the current invocation and
        /// cannot belong to an unloaded authored graph.
        /// </summary>
        internal IReadOnlyCollection<string> RemoveTemporaryWritableValueGraph(
            NeoValueOwnership ownership,
            string valueId, Member? sourceMember = null)
        {
            if (candidateReplay is not null)
            {
                if (ownership != NeoValueOwnership.Session)
                    throw new InvalidOperationException("Replay can only reclaim its Session allocations.");
                return RemoveReplayAllocationGraph(valueId);
            }

            sourceMember ??= TryInferMemberForValueId(
                valueId,
                out Member? inferred)
                    ? inferred
                    : null;
            var removed = new HashSet<string>();
            // A row a stored slot shares with this graph outlives it.
            var visited = new HashSet<string>();
            if (sharedValueIds.Count != 0)
            {
                var graph = new Dictionary<string, Member?>(System.StringComparer.Ordinal);
                CollectOwnedGraph(ownership, valueId, sourceMember, graph);
                if (SharedRowsKept(ownership, graph.Keys, graph) is { } kept)
                    visited.UnionWith(kept.Keys);
            }
            RemoveWritableValueAndDescendantsCore(
                ownership,
                valueId,
                sourceMember,
                visited,
                removed,
                announceRemoval: false);
            return removed;
        }

        private void RemoveWritableValueAndDescendantsCore(
            NeoValueOwnership ownership,
            string valueId,
            Member? sourceMember,
            HashSet<string> visited,
            HashSet<string>? removed,
            bool announceRemoval)
        {
            if (!visited.Add(valueId))
                return;
            ThrowIfUserWrite(ownership);
            var store = GetWritableStore(ownership);
            if (!store.values.TryGetValue(valueId, out var val))
                return;
            // Follow only authoritative owned edges. Lookup selections and
            // other reference payloads deliberately survive deletion. A
            // defensive visited set prevents malformed cyclic data from
            // overflowing the stack while retaining bottom-up removal.
            foreach (var child in EnumerateOwnedChildLinks(val, sourceMember))
            {
                NeoValueOwnership childOwnership =
                    ChildOwnership(child.member, ownership);
                if (childOwnership != ownership)
                    continue;
                RemoveWritableValueAndDescendantsCore(
                    ownership,
                    child.valueId,
                    child.member,
                    visited,
                    removed,
                    announceRemoval);
            }
            if (sourceMember is ListMember list && IsUnorderedList(list))
            {
                Member? entryMember = TryResolveCollectionEntryMember(sourceMember);
                NeoValueOwnership entryOwnership =
                    ChildOwnership(entryMember, ownership);
                if (entryMember is not null && entryOwnership == ownership)
                {
                    foreach (string memberId in EnumerateContainerMemberValueIds(ownership, valueId))
                    {
                        RemoveWritableValueAndDescendantsCore(
                            ownership,
                            memberId,
                            entryMember,
                            visited,
                            removed,
                            announceRemoval);
                    }
                }
            }
            TryResolveContainerIdForValueId(valueId, out string? memberContainerId);
            NoteDeparture(ownership, valueId, null);
            if (store.values.Remove(valueId))
            {
                removed?.Add(valueId);
                IndexStoreRemove(ownership, valueId);
                if (announceRemoval)
                {
                    TouchWritableStoreUpdatedAt(ownership);
                    PublishWritableValueChange(ownership, valueId);
                    if (memberContainerId is not null)
                    {
                        RaiseContainerChanged(ownership, memberContainerId);
                    }
                    if (ownership == PersistedOwnership)
                    {
                        RaiseSaveValueChanged(valueId);
                    }
                }
            }
        }

        internal void RemoveSaveValueAndDescendantsIfUnlinked(string valueId)
        {
            var removed = new HashSet<string>();
            RemoveWritableValueAndDescendantsIfUnlinked(
                NeoValueOwnership.Save,
                valueId,
                BuildReachableSaveValueIds(),
                removed);
        }

        internal IReadOnlyCollection<string> RemoveWritableValueAndDescendantsIfUnlinked(
            NeoValueOwnership ownership,
            string valueId)
        {
            var removed = new HashSet<string>();
            RemoveWritableValueAndDescendantsIfUnlinked(
                ownership,
                valueId,
                BuildReachableWritableValueIds(ownership),
                removed);
            return removed;
        }

        private void RemoveWritableValueAndDescendantsIfUnlinked(
            NeoValueOwnership ownership,
            string valueId,
            HashSet<string> reachable,
            HashSet<string> removed)
        {
            Member? sourceMember = TryInferMemberForValueId(valueId, out Member? inferred)
                ? inferred
                : null;
            RemoveWritableValueAndDescendantsIfUnlinked(
                ownership,
                valueId,
                reachable,
                sourceMember,
                new HashSet<string>(),
                removed);
        }

        internal IReadOnlyCollection<string> RemoveWritableValueAndDescendantsIfUnlinked(
            NeoValueOwnership ownership,
            string valueId,
            Member? sourceMember)
        {
            var removed = new HashSet<string>();
            RemoveWritableValueAndDescendantsIfUnlinked(
                ownership,
                valueId,
                BuildReachableWritableValueIds(ownership),
                sourceMember,
                new HashSet<string>(),
                removed);
            return removed;
        }

        private void RemoveWritableValueAndDescendantsIfUnlinked(
            NeoValueOwnership ownership,
            string valueId,
            HashSet<string> reachable,
            Member? sourceMember,
            HashSet<string> visited,
            HashSet<string> removed)
        {
            if (reachable.Contains(valueId))
                return;
            if (!visited.Add(valueId))
                return;
            ThrowIfUserWrite(ownership);
            var store = GetWritableStore(ownership);
            if (!store.values.TryGetValue(valueId, out var val))
                return;

            foreach (var child in EnumerateOwnedChildLinks(val, sourceMember))
            {
                NeoValueOwnership childOwnership =
                    ChildOwnership(child.member, ownership);
                if (childOwnership != ownership)
                    continue;
                RemoveWritableValueAndDescendantsIfUnlinked(
                    ownership,
                    child.valueId,
                    reachable,
                    child.member,
                    visited,
                    removed);
            }
            if (sourceMember is ListMember list && IsUnorderedList(list))
            {
                Member? entryMember = TryResolveCollectionEntryMember(sourceMember);
                NeoValueOwnership entryOwnership =
                    ChildOwnership(entryMember, ownership);
                if (entryMember is not null && entryOwnership == ownership)
                {
                    foreach (string memberId in EnumerateContainerMemberValueIds(ownership, valueId))
                    {
                        RemoveWritableValueAndDescendantsIfUnlinked(
                            ownership,
                            memberId,
                            reachable,
                            entryMember,
                            visited,
                            removed);
                    }
                }
            }
            TryResolveContainerIdForValueId(valueId, out string? memberContainerId);
            NoteDeparture(ownership, valueId, null);
            if (store.values.Remove(valueId))
            {
                removed.Add(valueId);
                IndexStoreRemove(ownership, valueId);
                TouchWritableStoreUpdatedAt(ownership);
                PublishWritableValueChange(ownership, valueId);
                if (memberContainerId is not null)
                {
                    RaiseContainerChanged(ownership, memberContainerId);
                }
                if (ownership == PersistedOwnership)
                {
                    RaiseSaveValueChanged(valueId);
                }
            }
        }


        internal bool TryGetWritableValue<TValue>(
            NeoValueOwnership ownership,
            string id,
            [NotNullWhen(true)] out TValue? value) where TValue : MemberValue
        {
            TryGetWritableValue(ownership, id, out MemberValue? row);
            value = row as TValue;
            return value is not null;
        }

        // Implemented on MemberValue for the reason TryGetValue is.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetWritableValue(
            NeoValueOwnership ownership,
            string id,
            [NotNullWhen(true)] out MemberValue? value)
        {
            bool observed = false;
            return TryGetWritableValueBeneath(null, ownership, id, ref observed, out value);
        }

        internal bool TryGetWritableValueBeneath(
            NeoWritePlan? searched,
            NeoValueOwnership ownership,
            string id,
            ref bool observed,
            [NotNullWhen(true)] out MemberValue? value)
        {
            if (ownership == NeoValueOwnership.Session && candidateReplay?.Allocations.TryGetValue(id, out MemberValue? allocated) == true)
            {
                value = allocated;
                return value is not null;
            }
            if (candidateReadPlan is { } readPlan
                && !ReferenceEquals(readPlan, searched)
                && readPlan.Rows.TryGetValue((ownership, id), out MemberValue? proposed))
            {
                value = proposed;
                return value is not null;
            }

            if (!observed)
            {
                NoteValueRead(id);
                observed = true;
            }
            if (ownership == NeoValueOwnership.Asset)
            {
                value = null;
                return false;
            }
            return GetWritableStore(ownership).values.TryGetValue(id, out value) && value is not null;
        }

        /// <summary>
        /// <see cref="TryGetWritableValue(NeoValueOwnership, string, out MemberValue)"/>
        /// through a node the caller keeps, as <see cref="ReadValue(NeoValueOwnership, string, ref NeoValueNode)"/>
        /// does for overlaid reads.
        /// </summary>
        internal MemberValue? ReadWritableValue(NeoValueOwnership ownership, string id, ref NeoValueNode? node)
        {
            if (ReadsCandidate)
            {
                TryGetWritableValue(ownership, id, out MemberValue? overlaid);
                return overlaid;
            }
            NoteValueRead(id, node);
            if (ownership == NeoValueOwnership.Asset)
                return null;
            if (node is not { live: true })
                node = ValueNode(id);
            return StoredRow(node, ownership);
        }

        private ProjectSaveData GetWritableStore(NeoValueOwnership ownership)
        {
            return ownership switch
            {
                NeoValueOwnership.Save => saveData,
                NeoValueOwnership.Session => sessionData,
                // A save client reads its user client's layer (P104 §4.3).
                NeoValueOwnership.User => userSource.userData,
                _ => throw new System.InvalidOperationException(
                    $"Ownership '{ownership}' does not have a writable store."),
            };
        }

        // -----------------------------------------------------------------
        // Unordered-list membership index (specs/list-member-and-tilegrid
        // -scaling.md §1.2/§3.3). Membership of an unordered list value is
        // the set of live rows whose `containerId` names it. The index is
        // layered like the value overlay: authored rows (data.values) plus
        // per-store overlay rows join; an overlay tombstone
        // (`mark: "removed"`) at a member id subtracts that member.
        // Built in one pass at load and maintained incrementally by the
        // store write/remove chokepoints below.
        // -----------------------------------------------------------------

        private Dictionary<string, HashSet<string>> authoredEntriesByContainer => authoredIndexes.entriesByContainer;
        private Dictionary<string, string> authoredContainerByRow => authoredIndexes.containerByRow;
        private readonly Dictionary<string, HashSet<string>> saveEntriesByContainer = new();
        private readonly Dictionary<string, string> saveContainerByRow = new();
        private readonly Dictionary<string, HashSet<string>> sessionEntriesByContainer = new();
        private readonly Dictionary<string, string> sessionContainerByRow = new();
        private readonly Dictionary<string, HashSet<string>> userEntriesByContainer = new();
        private readonly Dictionary<string, string> userContainerByRow = new();

        private void BuildMembershipIndex()
        {
            listenerSlotsDirty = true;
            if (!authoredIndexes.membershipBuilt)
            {
                foreach (var row in data.values.Values)
                {
                    if (row.changeListeners is not null)
                        authoredListenerRoots[row.id] = row;
                    if (string.IsNullOrEmpty(row.containerId))
                        continue;
                    AddMembership(
                        authoredEntriesByContainer, authoredContainerByRow, row.id, row.containerId!);
                }
                authoredIndexes.membershipBuilt = true;
            }
            RebuildStoreMembership(NeoValueOwnership.Save);
            RebuildStoreMembership(NeoValueOwnership.Session);
            if (ReferenceEquals(userSource, this))
                RebuildStoreMembership(NeoValueOwnership.User);
            RefreshListenerSources();
        }

        private void RebuildStoreMembership(NeoValueOwnership ownership)
        {
            membershipSnapshots.Clear();
            var (byContainer, byRow) = MembershipMaps(ownership);
            byContainer.Clear();
            byRow.Clear();
            foreach (var row in GetWritableStore(ownership).values.Values)
            {
                if (string.IsNullOrEmpty(row.containerId))
                    continue;
                AddMembership(byContainer, byRow, row.id, row.containerId!);
            }
        }

        private (Dictionary<string, HashSet<string>> byContainer, Dictionary<string, string> byRow)
            MembershipMaps(NeoValueOwnership ownership)
        {
            return ownership switch
            {
                NeoValueOwnership.Save => (saveEntriesByContainer, saveContainerByRow),
                NeoValueOwnership.Session => (sessionEntriesByContainer, sessionContainerByRow),
                NeoValueOwnership.User => (userSource.userEntriesByContainer, userSource.userContainerByRow),
                _ => throw new System.InvalidOperationException(
                    $"Ownership '{ownership}' does not have a membership index."),
            };
        }

        // Immutable chunks keep an iterator's order stable across edits.
        // Count is stored at every branch, so neither an index read nor an
        // edit needs to enumerate entries that precede it.
        internal sealed class Membership : IReadOnlyList<string>
        {
            private const int Chunk = 64;
            private readonly string[]? items;
            private readonly Membership? left;
            private readonly Membership? right;
            private readonly int height;
            private readonly string maximum;
            public int Count
            {
                get;
            }

            internal Membership(List<string> sorted) : this(sorted, 0, sorted.Count) { }

            private Membership(List<string> sorted, int start, int count)
            {
                Count = count;
                maximum = count == 0 ? string.Empty : sorted[start + count - 1];
                if (count <= Chunk)
                {
                    items = new string[count];
                    sorted.CopyTo(start, items, 0, count);
                    return;
                }
                int half = count / 2;
                left = new Membership(sorted, start, half);
                right = new Membership(sorted, start + half, count - half);
                height = 1 + System.Math.Max(left.height, right.height);
            }

            private Membership(string[] values)
            {
                items = values;
                Count = values.Length;
                maximum = Count == 0 ? string.Empty : values[Count - 1];
            }

            private Membership(Membership first, Membership second)
            {
                left = first;
                right = second;
                height = 1 + System.Math.Max(first.height, second.height);
                Count = first.Count + second.Count;
                maximum = second.maximum;
            }

            public string this[int index] => items != null ? items[index]
                : index < left!.Count ? left[index] : right![index - left.Count];

            // Small indexes fit in one page. Grid dependency checks walk
            // the immutable pages directly without allocating an enumerator.
            internal System.ReadOnlySpan<string> Page => items;
            internal bool Split(out Membership first, out Membership second)
            {
                first = left!;
                second = right!;
                return left != null;
            }

            public IEnumerator<string> GetEnumerator()
            {
                Stack<Membership>? stack = null;
                var page = this;
                while (true)
                {
                    while (page.items == null)
                    {
                        (stack ??= new(height)).Push(page.right!);
                        page = page.left!;
                    }
                    foreach (var id in page.items)
                        yield return id;
                    if (stack == null || stack.Count == 0)
                        yield break;
                    page = stack.Pop();
                }
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

            internal void CopyTo(object?[] target, int offset = 0)
            {
                if (items != null)
                {
                    System.Array.Copy(items, 0, target, offset, Count);
                    return;
                }
                left!.CopyTo(target, offset);
                right!.CopyTo(target, offset + left.Count);
            }

            // Point edits copy only a search path. When a transaction edits
            // much of a list, merge its sorted changes once instead of making
            // a new snapshot for every intermediate state nobody can read.
            internal Membership Apply(NeoClient client, string container, HashSet<string> changed,
                NeoWritePlan? plan, HashSet<string>? excluded = null)
            {
                if (changed.Count < 3 || changed.Count < Count / 8)
                {
                    var next = this;
                    foreach (string id in changed)
                        if (excluded?.Contains(id) != true)
                            next = next.Set(id, client.MemberVisible(container, id, plan));
                    return next;
                }
                var visible = client.RentIdList();
                var result = client.RentIdList();
                try
                {
                    foreach (string id in changed)
                        if (excluded?.Contains(id) != true && client.MemberVisible(container, id, plan))
                            visible.Add(id);
                    visible.Sort(System.StringComparer.Ordinal);
                    int i = 0;
                    bool different = false;
                    foreach (var id in this)
                    {
                        while (i < visible.Count && string.CompareOrdinal(visible[i], id) < 0)
                        {
                            result.Add(visible[i++]);
                            different = true;
                        }
                        if (i < visible.Count && visible[i] == id)
                            i++;
                        else if (changed.Contains(id))
                        {
                            different = true;
                            continue;
                        }
                        result.Add(id);
                    }
                    if (!different && i == visible.Count)
                        return this;
                    while (i < visible.Count)
                        result.Add(visible[i++]);
                    return result.Count == 0 ? Empty : new Membership(result);
                }
                finally
                {
                    client.ReturnIdList(visible);
                    client.ReturnIdList(result);
                }
            }

            internal static Membership Pair(string a, string b) =>
                new(string.CompareOrdinal(a, b) < 0 ? new[] { a, b } : new[] { b, a });

            internal bool Contains(string id)
            {
                var page = this;
                while (page.items == null)
                    page = string.CompareOrdinal(id, page.left!.maximum) <= 0 ? page.left : page.right!;
                return System.Array.BinarySearch(page.items, id, System.StringComparer.Ordinal) >= 0;
            }

            internal static readonly Membership Empty = new(System.Array.Empty<string>());

            internal Membership Set(string id, bool present)
            {
                if (items != null)
                {
                    int index = System.Array.BinarySearch(items, id, System.StringComparer.Ordinal);
                    if ((index >= 0) == present)
                        return this;
                    if (!present && Count == 1)
                        return Empty;
                    if (present && Count == Chunk)
                    {
                        var split = new List<string>(Count + 1);
                        split.AddRange(items);
                        split.Insert(~index, id);
                        return new Membership(split);
                    }
                    int prefix = present ? ~index : index;
                    var changed = new string[Count + (present ? 1 : -1)];
                    System.Array.Copy(items, changed, prefix);
                    if (present)
                        changed[prefix] = id;
                    int tail = prefix + (present ? 0 : 1);
                    System.Array.Copy(items, tail, changed, prefix + (present ? 1 : 0), Count - tail);
                    return new Membership(changed);
                }
                bool before = string.CompareOrdinal(id, left!.maximum) <= 0;
                var a = before ? left.Set(id, present) : left;
                var b = before ? right! : right!.Set(id, present);
                if (a == left && b == right)
                    return this;
                if (a.Count == 0 || b.Count == 0)
                    return a.Count == 0 ? b : a;
                // One insertion or removal changes the height by at most one.
                if (a.height > b.height + 1)
                {
                    var inner = a.right!;
                    return a.left!.height >= inner.height
                        ? new Membership(a.left, new Membership(inner, b))
                        : new Membership(new Membership(a.left, inner.left!), new Membership(inner.right!, b));
                }
                if (b.height > a.height + 1)
                {
                    var inner = b.left!;
                    return b.right!.height >= inner.height
                        ? new Membership(new Membership(a, inner), b.right)
                        : new Membership(new Membership(a, inner.left!), new Membership(inner.right!, b.right));
                }
                return new Membership(a, b);
            }
        }

        private sealed class MembershipIndex
        {
            internal Membership Snapshot;
            internal InlineMembership? Inline;
            internal HashSet<string>? Pending;
            internal MembershipIndex(Membership snapshot) => Snapshot = snapshot;
        }

        // An inline prefix retains declaration order. Stamped additions
        // follow it in ordinal order. Both halves survive iterator escape.
        private sealed class InlineMembership : IReadOnlyList<string>
        {
            internal readonly string[] Source;
            internal readonly HashSet<string> Included;
            private readonly Membership tail;

            internal InlineMembership(string[] source, HashSet<string> included, Membership tail)
            {
                Source = source;
                Included = included;
                this.tail = tail;
            }

            internal InlineMembership Apply(NeoClient client, string container, HashSet<string> changed,
                Membership previous, Membership snapshot)
            {
                var next = ReferenceEquals(tail, previous) && !changed.Overlaps(Included)
                    ? snapshot : tail.Apply(client, container, changed, null, Included);
                return ReferenceEquals(next, tail) ? this : new InlineMembership(Source, Included, next);
            }

            internal IReadOnlyList<string> Entries => tail.Count == 0 ? Source : this;

            public int Count => Source.Length + tail.Count;
            public string this[int index] => index < Source.Length ? Source[index] : tail[index - Source.Length];

            public IEnumerator<string> GetEnumerator()
            {
                foreach (string id in Source)
                    yield return id;
                foreach (string id in tail)
                    yield return id;
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        private bool hasInlineMembership;

        // Inline ids have no container stamp. Losing an entry invalidates
        // only lists with an actual reverse edge to that row.
        private void ForgetInlineMembership(string id)
        {
            if (hasInlineMembership)
            {
                using var parents = new PlacementParents(this, id);
                foreach (var parent in parents.Ids)
                    if (membershipSnapshots.TryGetValue(parent, out var index) && index.Inline?.Included.Contains(id) == true)
                        index.Inline = null;
            }
            foreach (var save in attachedSaveClients)
                save.ForgetInlineMembership(id);
        }

        private int membershipEpoch;
        private readonly Dictionary<string, MembershipIndex> membershipSnapshots = new(System.StringComparer.Ordinal);

        internal void IndexChangedMember(NeoWritePlan plan, string id, string? proposed)
        {
            Add(proposed);
            Add(sessionContainerByRow.GetValueOrDefault(id));
            Add(saveContainerByRow.GetValueOrDefault(id));
            Add(userSource.userContainerByRow.GetValueOrDefault(id));
            Add(authoredContainerByRow.GetValueOrDefault(id));
            Add(virtualContainerByRow.GetValueOrDefault(id));
            Add(AttachedUserClient?.virtualContainerByRow.GetValueOrDefault(id));

            void Add(string? container)
            {
                if (string.IsNullOrEmpty(container))
                    return;
                plan.IndexMember(container!, id);
            }
        }

        private void ChangeMembership(string container, string id)
        {
            if (membershipSnapshots.TryGetValue(container, out var index))
                (index.Pending ??= new(System.StringComparer.Ordinal)).Add(id);
            foreach (var save in attachedSaveClients)
                save.ChangeMembership(container, id);
        }

        private void ForgetMembership(string id)
        {
            if (membershipSnapshots.Count == 0 && attachedSaveClients.Count == 0)
                return;
            Forget(sessionContainerByRow);
            Forget(saveContainerByRow);
            Forget(userSource.userContainerByRow);
            if (AttachedUserClient != null)
                Forget(userSource.virtualContainerByRow);
            Forget(virtualContainerByRow);
            Forget(authoredContainerByRow);

            void Forget(Dictionary<string, string> byRow)
            {
                if (byRow.TryGetValue(id, out string? container))
                    ChangeMembership(container, id);
            }
        }

        private void AddMembership(
            Dictionary<string, HashSet<string>> byContainer,
            Dictionary<string, string> byRow,
            string rowId,
            string containerId)
        {
            if (!byContainer.TryGetValue(containerId, out var members))
            {
                members = new HashSet<string>();
                byContainer[containerId] = members;
            }
            if (members.Add(rowId))
                ChangeMembership(containerId, rowId);
            byRow[rowId] = containerId;
        }

        // Validation proved that every row has exactly one Session source,
        // no prior container and no Save counterpart. Publish identity once,
        // even if a staged coordinate put the removal first in the plan.
        private void InstallTransferredRow(MemberValue row)
        {
            const NeoValueOwnership source = NeoValueOwnership.Session;
            const NeoValueOwnership target = NeoValueOwnership.Save;
            string id = row.id;
            saveData.values[id] = row;
            sessionData.values.Remove(id);
            IndexStoreWrite(target, row, fromSession: true);
            IndexStoreRemove(source, id, transferred: row);
        }

        private void TrackFootprintPin(string id)
        {
            if (footprintPins.Count != 0 && TryFootprintRoot(id, out var root) && id != root
                && footprintPins.TryGetValue(root, out var pins))
                pins.Add(id);
        }

        /// <summary>Index maintenance chokepoint for a store write at <c>value.id</c>.</summary>
        private void IndexStoreWrite(NeoValueOwnership ownership, MemberValue value, NeoValueNode? node = null, bool fromSession = false, bool fresh = false)
        {
            if (ownership == NeoValueOwnership.Save && pendingFields.Count != 0 && pendingFields.TryGetValue(value.id, out var old) && !ReferenceEquals(old, value))
                pendingFields.Remove(value.id);
            if (ownership == NeoValueOwnership.Session)
                NoteOwnSessionRow(value.id);
            IndexCopiedListeners(ownership, value.id, value.copiedChangeListeners);
            NoteEffectRowChange(ownership, value.id, value);
            TrackFootprintPin(value.id);
            if (value.containerId is not null)
                TrackFootprintPin(value.containerId);
            if (value.IsRemoved)
                ForgetInlineMembership(value.id);
            SyncStoredValueNode(ownership, value, node, fromSession);
            bool inserted = fromSession || fresh;
            if (!inserted || value is ObjectMemberValue or ArrayMemberValue || value.comparer is not null)
                IndexPlacementParent(ownership, value);
            if (!inserted || value is ObjectMemberValue)
                IndexLookupBindingRow(ownership, value.id, value);
            var (byContainer, byRow) = MembershipMaps(ownership);
            if (!inserted)
                ForgetMembership(value.id);
            if (!inserted && byRow.TryGetValue(value.id, out var previousContainerId)
                && previousContainerId != value.containerId)
            {
                if (byContainer.TryGetValue(previousContainerId, out var previousMembers))
                {
                    previousMembers.Remove(value.id);
                }
                byRow.Remove(value.id);
            }
            if (!string.IsNullOrEmpty(value.containerId))
            {
                AddMembership(byContainer, byRow, value.id, value.containerId!);
            }
            if (ownership == NeoValueOwnership.User)
                NoteUserRowChanged(value.id, value);
        }

        /// <summary>Index maintenance chokepoint for a store removal at <paramref name="id"/>.</summary>
        private void IndexStoreRemove(NeoValueOwnership ownership, string id, MemberValue? transferred = null)
        {
            if (ownership == NeoValueOwnership.Save && pendingFields.Remove(id, out var removed))
            {
                removed.inlineFields?.pendingView?.Dispose();
                if (transferred == null && removed.inlineFields?.layout != null && removed.StoredCount == 0)
                {
                    if (IsDeparted(id))
                        (departingPlacements ??= new()).Add(removed);
                    else
                        ReleasePlacement(removed);
                }
            }
            IndexCopiedListeners(ownership, id, null);
            RemoveListenerDefault(ownership, id);
            NoteEffectRowChange(ownership, id, null);
            if (transferred is not null)
            {
                if (transferred is ObjectMemberValue or ArrayMemberValue || transferred.comparer is not null)
                    UnindexPlacementParent(ownership, id);
                if (transferred is ObjectMemberValue)
                    IndexLookupBindingRow(ownership, id, null);
                return;
            }
            if (ownership == NeoValueOwnership.Session)
                SyncRemovedSessionValueNode(id);
            else
                SyncValueNode(id);
            UnindexPlacementParent(ownership, id);
            IndexLookupBindingRow(ownership, id, null);
            var (byContainer, byRow) = MembershipMaps(ownership);
            membershipSnapshots.Remove(id);
            ForgetInlineMembership(id);
            ForgetMembership(id);
            if (byRow.TryGetValue(id, out var containerId))
            {
                if (byContainer.TryGetValue(containerId, out var members))
                {
                    members.Remove(id);
                }
                byRow.Remove(id);
            }
            if (ownership == NeoValueOwnership.User)
                NoteUserRowChanged(id, null);
        }

        // -----------------------------------------------------------------
        // Storage partitions (specs/list-member-and-tilegrid-scaling.md
        // §6). A partition is a named subset of the authored values map that
        // ships in its own file, named by `project.json`'s partition index,
        // and isn't read until loaded. Loading merges the partition's rows
        // into the ONE authored dictionary (in-memory stays a single map per
        // ownership); unloading removes exactly those rows again.
        //
        // Each world grid has its own partition, `world:<gridValueId>`, which
        // covers ONLY the grid's `Children` placement subtree. The grid root
        // row and its light metadata (CellSize, PixelsPerUnit, DisplayName,
        // and the palette reference lookups Tiles/TileLayers/Objects/
        // ObjectLayers) stay in the main partition, so worlds are enumerable
        // and nameable without loading heavy placement content. The first
        // read of a grid's `Children` loads its partition.
        //
        // Partition subtrees are asset content by contract (Save/Session
        // storage overrides force the "main" partition on the web side), so
        // load/unload never touches the authored-ownership overlay map.
        // -----------------------------------------------------------------

        private readonly Dictionary<string, HashSet<string>> loadedPartitionRowIds = new();

        // Set while the whole project replays. Rows of a partition that loads
        // then replay after the roots that contain them.
        private List<MemberValue>? partitionRowsAwaitingReplay;

        /// <summary>Partition keys currently merged into the authored values map.</summary>
        public IReadOnlyCollection<string> LoadedValuePartitions => loadedPartitionRowIds.Keys;

        /// <summary>
        /// Raised after a partition's rows are merged into (load) or removed
        /// from (unload) the authored values map. Derived indexes over
        /// authored content (tile grid lookup caches) key on this to drop and
        /// lazily rebuild.
        /// </summary>
        internal event System.Action<string>? OnValuePartitionChanged;

        // Every live List wrapper, and every class wrapper holding a field
        // that starts a partition. A set, not the event: each wrapper joining
        // a multicast delegate copied the whole invocation list, O(lists) per
        // wrapper.
        private readonly HashSet<NeoMember> partitionWatchers = new();

        internal void WatchValuePartitions(NeoMember node) => partitionWatchers.Add(node);

        internal void UnwatchValuePartitions(NeoMember node) => partitionWatchers.Remove(node);

        /// <param name="rowIds">The rows that joined or left the authored values.</param>
        /// <param name="containerIds">The unordered lists those rows belong to.</param>
        private void RaiseValuePartitionChanged(string mapKey, HashSet<string> rowIds, HashSet<string> containerIds)
        {
            OnValuePartitionChanged?.Invoke(mapKey);
            foreach (NeoMember node in NeoCollections.Snapshot(partitionWatchers))
                if (!node.isDisposed)
                    node.HandleValuePartitionChanged(rowIds, containerIds);
        }

        /// <summary>True when the partition's rows are currently loaded.</summary>
        public bool IsValuePartitionLoaded(string mapKey) =>
            loadedPartitionRowIds.ContainsKey(mapKey);

        private bool AllPartitionsLoaded => loadedPartitionRowIds.Count >= data.valuePartitions.Count;

        /// <summary>True when the export ships a partition under <paramref name="mapKey"/>.</summary>
        internal bool HasValuePartition(string mapKey) => data.valuePartitions.Contains(mapKey);

        /// <summary>True when a grid's placement partition ships but isn't loaded.</summary>
        internal bool IsWorldPartitionUnloaded(string gridValueId)
        {
            if (AllPartitionsLoaded)
                return false;
            string key = MakeWorldPartitionKey(gridValueId);
            return HasValuePartition(key) && !IsValuePartitionLoaded(key);
        }

        /// <summary>
        /// Loads the partition <paramref name="member"/>'s value under
        /// <paramref name="ownerId"/> starts, before that value is read.
        /// Does nothing for a member that shares its owner's partition, or
        /// when the export ships none under its key: a grid created at
        /// runtime, or one authored in the main partition.
        /// </summary>
        internal void EnsureMemberPartitionLoaded(Member member, string ownerId)
        {
            if (AwaitedPartition(member, ownerId) is { } mapKey)
                LoadValuePartition(mapKey);
        }

        /// <summary>True for a saved row whose partition ships but isn't loaded.</summary>
        internal bool AwaitsPartition(MemberValue row) =>
            !AllPartitionsLoaded && row.mapKey is { } mapKey && !IsValuePartitionLoaded(mapKey) && HasValuePartition(mapKey);

        /// <summary>
        /// The unloaded partition that holds <paramref name="id"/>, whose
        /// loaded row is <paramref name="row"/>. The departed rows an unload
        /// hook reads have none, and neither do rows that another client of
        /// the same project data already merged. The user client reads what
        /// the save client loads.
        /// </summary>
        private string? UnloadedPartitionOf(string id, MemberValue? row)
        {
            if (AllPartitionsLoaded || IsUserClient || data.values.ContainsKey(id) || ReadsDepartedRows(id))
                return null;
            if (row is not null)
                return AwaitsPartition(row) ? row.mapKey : null;
            return data.valuePartitions.FindPartitionOf(id) is { } mapKey && !IsValuePartitionLoaded(mapKey) ? mapKey : null;
        }

        /// <summary>
        /// Loads the grid that holds a referenced row, when it isn't loaded.
        /// <paramref name="row"/> is what the caller read: null, or the save's
        /// copy. When this returns true, read the row again.
        /// </summary>
        internal bool LoadReferencedPartition(string id, MemberValue? row)
        {
            if (UnloadedPartitionOf(id, row) is not { } mapKey)
                return false;
            LoadValuePartition(mapKey);
            return true;
        }

        /// <summary>The shipped partition <paramref name="member"/>'s value starts, while it isn't loaded.</summary>
        internal string? AwaitedPartition(Member member, string ownerId)
        {
            if (member.storageKey is null || AllPartitionsLoaded)
                return null;
            string? mapKey = ResolveCreatedValueMapKey(member, parentMapKey: null, ownerId);
            return mapKey is not null && HasValuePartition(mapKey) && !IsValuePartitionLoaded(mapKey) ? mapKey : null;
        }

        /// <summary>Whether any class member stored at <paramref name="schemaKey"/> starts its own partition.</summary>
        private bool OpensPartition(string schemaKey)
        {
            if (AllPartitionsLoaded)
                return false;
            if (partitionSchemaKeys is null)
            {
                partitionSchemaKeys = new HashSet<string>();
                foreach (NeoSchemaClass owner in data.classes.Values)
                    foreach (var entry in owner.schema)
                        if (data.members.TryGetValue(entry.Value, out Member? member) && member.storageKey is not null)
                            partitionSchemaKeys.Add(entry.Key);
            }
            return partitionSchemaKeys.Contains(schemaKey);
        }

        // The schema never changes under a client, so its keys are found once.
        private HashSet<string>? partitionSchemaKeys;

        /// <summary>The partition key a world grid's placement subtree is stamped with.</summary>
        public static string MakeWorldPartitionKey(string gridValueId) => $"world:{gridValueId}";

        /// <summary>
        /// Merges the partition's typed rows into the authored values map,
        /// updating the membership index incrementally and invalidating
        /// derived indexes. The partition's file is read, typed and validated
        /// once per <see cref="ProjectData"/>; later loads, by this client or
        /// another over the same schema, reuse its rows. Idempotent — loading a
        /// loaded partition is a no-op. Throws when the export has no such
        /// partition (listing the available keys).
        /// </summary>
        public void LoadValuePartition(string mapKey)
        {
            // Getter watchers hear the dropped memo once the partition's
            // rows and indexes are current.
            HoldGetterChanges();
            try
            {
                LoadValuePartitionRows(mapKey);
            }
            finally
            {
                ReleaseGetterChanges();
            }
        }

        private void LoadValuePartitionRows(string mapKey)
        {
            EnsureNotDisposed();
            // A write or variant being prepared answers reads from its own rows.
            using var committed = ReadCommitted();
            if (string.IsNullOrEmpty(mapKey))
            {
                throw new System.ArgumentException(
                    "Partition mapKey cannot be null or empty.", nameof(mapKey));
            }
            if (loadedPartitionRowIds.ContainsKey(mapKey))
                return;
            if (!data.valuePartitions.Contains(mapKey))
            {
                throw new System.ArgumentOutOfRangeException(
                    nameof(mapKey),
                    $"Project export has no value partition '{mapKey}'. Available partitions: [{string.Join(", ", AvailableValuePartitionKeys())}].");
            }
            if (constructionRestarts)
            {
                neededPartition ??= mapKey;
                throw new NeoConstructionRestart(mapKey);
            }

            NeoLoadedValuePartition partition = data.valuePartitions.Load(mapKey);
            IReadOnlyDictionary<string, MemberValue> rows = partition.Rows;
            foreach (string rowId in rows.Keys)
            {
                if (data.values.ContainsKey(rowId))
                {
                    throw new System.InvalidOperationException(
                        $"Value partition '{mapKey}' row '{rowId}' collides with a value id already loaded in another partition or the main partition.");
                }
            }

            bool rebased = RebaseTileEdits(mapKey, rows);
            authoredClassOwnedRoots = null;
            InvalidateGetterMemo();
            var containerIds = new HashSet<string>();
            foreach (MemberValue row in rows.Values)
            {
                data.values[row.id] = row;
                if (row.changeListeners is not null)
                {
                    authoredListenerRoots[row.id] = row;
                    RefreshListenerSources();
                    listenerSlotsDirty = true;
                }
                InvalidateListenerOwner(NeoValueOwnership.Asset, row.id);
                InvalidateListenerOwner(NeoValueOwnership.Save, row.id);
                InvalidateListenerOwner(NeoValueOwnership.User, row.id);
                InvalidateListenerOwner(NeoValueOwnership.Session, row.id);
                if (!string.IsNullOrEmpty(row.containerId))
                {
                    containerIds.Add(row.containerId!);
                    AddMembership(
                        authoredEntriesByContainer, authoredContainerByRow, row.id, row.containerId!);
                }
            }
            loadedPartitionRowIds[mapKey] = partition.RowIds;
            if (authoredIndexes.removedRows != 0 || authoredValueInferenceIndex?.Extend(rows) == false)
                authoredValueInferenceIndex = null;
            authoredIndexes.removedRows = System.Math.Max(0, authoredIndexes.removedRows - rows.Count);
            if (rebased)
                RebuildStoreMembership(NeoValueOwnership.Save);
            data.valuesEpoch++;
            foreach (MemberValue row in rows.Values)
                NoteEffectPartitionRow(row);
            NoteEffectPartitionChange(loaded: true);
            // The merged rows are now reachable from the main map (a grid's
            // Children list hangs off a main-resident grid root). Classify
            // them before their sparse roots replay: an expansion stamps its
            // virtual rows with the root's ownership at install time.
            if (authoredOwnershipBuilt && !ExtendAuthoredOwnership(rows))
                BuildAuthoredOwnershipMap();
            // A partition owns its placement roots. Replaying only those rows
            // avoids O(project) work and prevents an unrelated malformed root
            // elsewhere in the corpus from breaking this load. During client
            // CONSTRUCTION the roots replay resolves `root` through do not
            // exist yet — a world-grid member inside the root tree triggers
            // this load — so the merged rows wait for the constructor's own
            // full InitializeVirtualInstanceValues pass instead.
            IReadOnlyCollection<MemberValue> replayRows = partition.ReplayRows(mapKey, PersistedData.values);
            try
            {
                if (partitionRowsAwaitingReplay is { } awaiting)
                    awaiting.AddRange(replayRows);
                else if (virtualInstanceReplayReady)
                {
                    replayRows = WithRootsAwaitingOwner(replayRows);
                    InitializeVirtualInstanceValuesForLoadedRows(replayRows);
                }
                // Saved rows under the partition have slots now (P127 §15).
                PlaceUnplacedSaveRows();
            }
            catch (System.Exception error)
            {
                // A failed load leaves the partition unloaded, as it was.
                UnloadValuePartitionRows(mapKey, replayRows);
                if (error is SaveRowRefusal)
                    throw new NeoSaveValueRefusedException(NeoSaveFormat.P127Revision, $"{error.Message} Value partition '{mapKey}' was not loaded.");
                throw;
            }
            InvalidateSharedEvaluationContext();
            RaiseValuePartitionChanged(mapKey, partition.RowIds, containerIds);
        }

        /// <summary>
        /// Removes a loaded partition's authored rows and the derived
        /// index entries / member wrappers touching them. Throws when the
        /// partition isn't loaded, and when a save/session overlay still
        /// shadows a row in the partition — unloading with pending overlay
        /// writes is a caller bug (commit or discard them first).
        /// </summary>
        public void UnloadValuePartition(string mapKey)
        {
            // Getter watchers hear the dropped memo once the partition's
            // rows and indexes are current.
            HoldGetterChanges();
            try
            {
                UnloadValuePartitionRows(mapKey);
            }
            finally
            {
                ReleaseGetterChanges();
            }
        }

        /// <param name="failedReplay">
        /// The rows of a load that failed before announcing itself. The save's
        /// rows among them stay, and no change is raised.
        /// </param>
        private void UnloadValuePartitionRows(string mapKey, IReadOnlyCollection<MemberValue>? failedReplay = null)
        {
            EnsureNotDisposed();
            if (!loadedPartitionRowIds.TryGetValue(mapKey, out var rowIds))
            {
                throw new System.InvalidOperationException(
                    $"Value partition '{mapKey}' is not loaded. Loaded partitions: [{string.Join(", ", loadedPartitionRowIds.Keys)}].");
            }
            if (failedReplay is null)
            {
                ThrowIfOverlayShadowsPartition(NeoValueOwnership.Save, mapKey, rowIds);
                ThrowIfOverlayShadowsPartition(NeoValueOwnership.Session, mapKey, rowIds);
            }
            // Capture origins before any parent, position, or placement row leaves.
            foreach (string rowId in rowIds)
                NoteDeparture(rowId, RowLayer.Asset, null);
            IReadOnlyCollection<string> virtualRowIds =
                ClearVirtualInstanceValuesForRows(
                    failedReplay ?? data.valuePartitions.Load(mapKey).ReplayRows(mapKey, PersistedData.values));
            var departing = new HashSet<string>(rowIds);
            departing.UnionWith(virtualRowIds);
            DisposeWrappersTouchingRows(departing);
            var containerIds = new HashSet<string>();
            foreach (var rowId in rowIds)
            {
                if (data.values.TryGetValue(rowId, out var unloaded))
                    NoteEffectPartitionRow(unloaded);
                if (authoredContainerByRow.TryGetValue(rowId, out var containerId))
                {
                    if (authoredEntriesByContainer.TryGetValue(containerId, out var members))
                    {
                        members.Remove(rowId);
                    }
                    containerIds.Add(containerId);
                    ChangeMembership(containerId, rowId);
                    authoredContainerByRow.Remove(rowId);
                }
                if (data.values.Remove(rowId))
                    authoredIndexes.removedRows++;
                if (authoredListenerRoots.Remove(rowId))
                {
                    RefreshListenerSources();
                    listenerSlotsDirty = true;
                }
                InvalidateListenerOwner(NeoValueOwnership.Asset, rowId);
                InvalidateListenerOwner(NeoValueOwnership.Save, rowId);
                InvalidateListenerOwner(NeoValueOwnership.User, rowId);
                InvalidateListenerOwner(NeoValueOwnership.Session, rowId);
            }
            data.valuesEpoch++;
            authoredValueInferenceIndex = null;
            authoredClassOwnedRoots = null;
            InvalidateGetterMemo();
            NoteEffectPartitionChange(loaded: false);
            loadedPartitionRowIds.Remove(mapKey);
            if (authoredOwnershipBuilt)
                BuildAuthoredOwnershipMap();
            InvalidateSharedEvaluationContext();
            if (failedReplay is null)
                RaiseValuePartitionChanged(mapKey, rowIds, containerIds);
        }

        private IEnumerable<string> AvailableValuePartitionKeys() => data.valuePartitions.Keys;

        private void ThrowIfOverlayShadowsPartition(
            NeoValueOwnership ownership,
            string mapKey,
            HashSet<string> rowIds)
        {
            foreach (var pair in GetWritableStore(ownership).values)
            {
                bool inPartition = rowIds.Contains(pair.Key) || pair.Value.mapKey == mapKey;
                if (!inPartition)
                    continue;
                throw new System.InvalidOperationException(
                    $"Cannot unload value partition '{mapKey}': the {ownership} overlay still shadows row '{pair.Key}' in that partition. Commit or discard the overlay writes before unloading.");
            }
        }

        /// <summary>
        /// Disposes every registered <see cref="NeoMember"/> wrapper (and
        /// generated class value) bound to one of the partition rows being
        /// unloaded, so no live wrapper keeps referencing a removed row.
        /// </summary>
        internal void DisposeWrappersTouchingRows(IEnumerable<string> rowIds)
        {
            HashSet<string> rowIdSet = rowIds as HashSet<string>
                ?? new HashSet<string>(rowIds);
            if (rowIdSet.Count == 0)
                return;
            // Most ids have no wrapper. Collect the few that do without
            // copying each id's nodes into an array first.
            var staleNodes = new HashSet<NeoMember>();
            foreach (string rowId in rowIdSet)
            {
                if (!nodesByValueId.TryGetValue(rowId, out object? nodes))
                    continue;
                if (nodes is HashSet<NeoMember> set)
                    staleNodes.UnionWith(set);
                else
                    staleNodes.Add((NeoMember)nodes);
            }
            var staleGenerated = new List<NeoGeneratedClassValue>();
            foreach (string rowId in rowIdSet)
            {
                if (!generatedValuesByValueId.TryGetValue(rowId, out object? wrappers))
                    continue;
                if (wrappers is HashSet<NeoGeneratedClassValue> set)
                {
                    foreach (var generated in set)
                        if (generated.valueId == rowId)
                            staleGenerated.Add(generated);
                }
                else if (((NeoGeneratedClassValue)wrappers).valueId == rowId)
                {
                    staleGenerated.Add((NeoGeneratedClassValue)wrappers);
                }
            }
            foreach (var generated in staleGenerated)
            {
                generated.Dispose();
            }
            foreach (var node in staleNodes)
            {
                node.Dispose();
            }
        }

        /// <summary>
        /// Partition-stamp inheritance chokepoint for overlay writes (spec
        /// §6): a row written without a stamp inherits, in order, the stamp
        /// of its committed writable row, a lower save row, its authored row,
        /// then its containment container's effective stamp (created
        /// member rows live in their container's partition), or that of the
        /// constructed row it writes over. Rows that
        /// resolve no stamp are main-partition and stay unstamped.
        /// </summary>
        private void StampMapKeyForWrite(NeoValueOwnership ownership, MemberValue value)
        {
            if (!string.IsNullOrEmpty(value.mapKey))
                return;
            // A committed writable row already has a partition, including main
            // (null). Reparenting may have changed it from the authored stamp.
            if (GetWritableStore(ownership).values.TryGetValue(value.id, out MemberValue? existing)
                && !existing.IsRemoved)
            {
                value.mapKey = existing.mapKey;
                return;
            }
            if (ownership == NeoValueOwnership.Session
                && saveData.values.TryGetValue(value.id, out MemberValue? saved)
                && !saved.IsRemoved)
            {
                value.mapKey = saved.mapKey;
                return;
            }
            data.values.TryGetValue(value.id, out MemberValue? authored);

            if (authored is not null)
            {
                value.mapKey = authored.mapKey;
                return;
            }
            value.mapKey = string.IsNullOrEmpty(value.containerId)
                ? rowIndex.GetValueOrDefault(value.id).row?.mapKey
                : ResolveValueRow(value.containerId!)?.mapKey;
        }

        /// <summary>
        /// Resolves the container the row at <paramref name="valueId"/>
        /// belongs to (its stamped <see cref="MemberValue.containerId"/>),
        /// looking across all layers — including through overlay tombstones,
        /// which carry no containerId themselves but subtract an authored or
        /// lower-layer member.
        /// </summary>
        internal bool TryResolveContainerIdForValueId(
            string valueId,
            [NotNullWhen(true)] out string? containerId)
        {
            if (sessionContainerByRow.TryGetValue(valueId, out var sessionContainer))
            {
                containerId = sessionContainer;
                return true;
            }
            if (saveContainerByRow.TryGetValue(valueId, out var saveContainer))
            {
                containerId = saveContainer;
                return true;
            }
            if (userSource.userContainerByRow.TryGetValue(valueId, out var userContainer))
            {
                containerId = userContainer;
                return true;
            }
            if (authoredContainerByRow.TryGetValue(valueId, out var authoredContainer))
            {
                containerId = authoredContainer;
                return true;
            }
            if (virtualContainerByRow.TryGetValue(valueId, out var virtualContainer)
                || AttachedUserClient?.virtualContainerByRow.TryGetValue(valueId, out virtualContainer) == true)
            {
                containerId = virtualContainer;
                return true;
            }
            containerId = null;
            return false;
        }

        /// <summary>
        /// Live member ids of the unordered list value at
        /// <paramref name="containerValueId"/>, id-sorted (ordinal) for
        /// deterministic enumeration. Respects the overlay cascade AND the
        /// null-vs-present discriminator: the container value resolves
        /// through the overlay (session → save → authored); a missing,
        /// tombstoned, or <c>null</c>-valued container yields no members.
        /// </summary>
        internal IReadOnlyList<string> GetUnorderedListEntryIds(string containerValueId, IComparer<string>? order = null)
        {
            var containerRow = ResolveValueRow(containerValueId);
            if (containerRow is null)
                return System.Array.Empty<string>();
            if (containerRow.IsRemoved)
                return System.Array.Empty<string>();
            if (containerRow is not ArrayMemberValue arrayRow)
                return System.Array.Empty<string>();
            if (arrayRow.value is null)
                return System.Array.Empty<string>();

            return LiveContainerEntries(containerValueId, order);
        }

        internal IReadOnlyList<string> JoinedEntries(ArrayMemberValue list)
        {
            string[] source = list.value!;
            var joined = GetUnorderedListEntryIds(list.id);
            if (source.Length == 0)
                return joined;

            MembershipIndex? index = null;
            if (joined is Membership && candidateReadPlan == null
                && membershipSnapshots.TryGetValue(list.id, out index)
                && index.Inline is { } cached && ReferenceEquals(cached.Source, source))
            {
                if (readScopes != 0)
                    NoteValueReads(source);
                return cached.Entries;
            }

            // Only cache a complete, live prefix. A missing row can appear
            // later without a stamp, including during candidate replay.
            var seen = RentIdSet();
            bool retained = false;
            try
            {
                List<string>? filtered = null;
                for (int i = 0; i < source.Length; i++)
                {
                    string id = source[i];
                    if (!string.IsNullOrEmpty(id) && seen.Add(id) && ResolveValueRow(id) is { IsRemoved: false })
                    {
                        filtered?.Add(id);
                        continue;
                    }
                    if (filtered == null)
                    {
                        filtered = new List<string>(source.Length);
                        for (int j = 0; j < i; j++)
                            filtered.Add(source[j]);
                    }
                }
                if (filtered == null && index != null)
                {
                    var tail = index.Snapshot;
                    if (tail.Count != 0)
                        foreach (string id in source)
                            tail = tail.Set(id, false);
                    hasInlineMembership = true;
                    index.Inline = new InlineMembership(source, seen, tail);
                    retained = true;
                    return index.Inline.Entries;
                }
                foreach (string id in joined)
                    if (seen.Add(id))
                        (filtered ??= new List<string>(source)).Add(id);
                return filtered is null ? source : filtered;
            }
            finally
            {
                if (!retained)
                    ReturnIdSet(seen);
            }
        }

        private bool UsesMembershipIndex => candidateReplay == null
            && replayDefaultGraph == null && departedReads == DepartedReads.None
            && SetRemovals == null && !isReplayingVirtualInstance
            && ActiveScriptContext?.allocationTracker.HasDetachedEntries != true;

        // Reference identity is the version of an unordered list. Its array row
        // alone cannot tell whether the membership changed.
        internal object? MembershipVersion(MemberValue source)
        {
            if (!UsesMembershipIndex || candidateReadPlan != null || membershipEpoch != data.valuesEpoch
                || !membershipSnapshots.TryGetValue(source.id, out var index))
                return null;
            if (index.Pending is { Count: > 0 })
                LiveContainerEntries(source.id);
            if (source is ArrayMemberValue { value: { Length: > 0 } inline })
                return ReferenceEquals(index.Inline?.Source, inline) ? index.Inline : null;
            return index.Snapshot;
        }

        // An unstamped override inherits membership. NoContainer explicitly ends it.
        private string? EffectiveContainer(MemberValue? row) =>
            row is { IsRemoved: false } ? row.containerId ?? authoredContainerByRow.GetValueOrDefault(row.id) : null;

        // Resolve only changed edges. A null stamp can inherit membership
        // from a lower store, while a tombstone hides it in every store.
        internal bool MemberVisible(string container, string id, NeoWritePlan? plan)
        {
            MemberValue? row = plan == null ? PeekValueRow(id) : plan.Resolve(id);
            if (row == null || row.IsRemoved)
                return false;
            if (row.containerId is not null)
                return row.containerId == container;
            if (plan?.DetachedObjects?.ContainsKey(id) == true)
                return false;
            return authoredContainerByRow.GetValueOrDefault(id) == container
                || virtualContainerByRow.GetValueOrDefault(id) == container
                || AttachedUserClient?.virtualContainerByRow.GetValueOrDefault(id) == container
                || Holds(sessionContainerByRow, NeoValueOwnership.Session)
                || Holds(saveContainerByRow, NeoValueOwnership.Save)
                || Holds(userSource.userContainerByRow, NeoValueOwnership.User);

            bool Holds(Dictionary<string, string> map, NeoValueOwnership scope) =>
                map.GetValueOrDefault(id) == container
                    && (plan == null || !plan.Rows.TryGetValue((scope, id), out var staged) || staged?.containerId == container);
        }

        // The caller has already resolved a non-null list in the active view.
        private IReadOnlyList<string> LiveContainerEntries(string containerValueId, IComparer<string>? order = null)
        {
            // Script batches stage their collections separately. An unrelated
            // pending write cannot change the membership of this container.
            bool indexed = order == null && UsesMembershipIndex;
            if (indexed)
            {
                if (membershipEpoch != data.valuesEpoch)
                {
                    membershipSnapshots.Clear();
                    membershipEpoch = data.valuesEpoch;
                }
                if (!membershipSnapshots.TryGetValue(containerValueId, out var index))
                {
                    // Build the base once, even when the first read is from a
                    // candidate. A membership read consumes the container;
                    // entry contents are tracked only when actually read.
                    index = new MembershipIndex(BuildMembership(containerValueId));
                    membershipSnapshots[containerValueId] = index;
                }
                if (index.Pending is { Count: > 0 } pending)
                {
                    var previous = index.Snapshot;
                    index.Snapshot = previous.Apply(this, containerValueId, pending, null);
                    index.Inline = index.Inline?.Apply(this, containerValueId, pending, previous, index.Snapshot);
                    pending.Clear();
                }
                return candidateReadPlan is { StagesOnlyLeaves: false } plan
                    ? plan.MembershipFor(containerValueId, index.Snapshot) : index.Snapshot;
            }
            int capacity = authoredEntriesByContainer.TryGetValue(containerValueId, out var authored) ? authored.Count : 0;
            if (saveEntriesByContainer.TryGetValue(containerValueId, out var saved))
                capacity = System.Math.Max(capacity, saved.Count);
            var members = new List<string>(capacity);
            var seen = RentIdSet();
            try
            {
                CollectLiveMembers(authoredEntriesByContainer, containerValueId, seen, members);
                CollectLiveMembers(virtualEntriesByContainer, containerValueId, seen, members);
                if (AttachedUserClient is { } userClient)
                    CollectLiveMembers(userClient.virtualEntriesByContainer, containerValueId, seen, members);
                CollectLiveMembers(saveEntriesByContainer, containerValueId, seen, members, NeoValueOwnership.Save);
                CollectLiveMembers(sessionEntriesByContainer, containerValueId, seen, members, NeoValueOwnership.Session);
                CollectLiveMembers(userSource.userEntriesByContainer, containerValueId, seen, members, NeoValueOwnership.User);
                if (candidateReplay is not null)
                {
                    CollectLiveMembers(candidateReplay.ContainerMembers, containerValueId, seen, members);
                    CollectLiveMembers(candidateReplay.VirtualContainerMembers, containerValueId, seen, members);
                }
                if (candidateReadPlan is not null)
                {
                    foreach (string memberId in candidateReadPlan.ContainerCandidates(containerValueId))
                    {
                        if (!seen.Add(memberId))
                            continue;
                        MemberValue? row = ResolveValueRow(memberId);
                        if (row is null || row.IsRemoved || row.containerId != containerValueId)
                            continue;
                        members.Add(memberId);
                    }
                }
            }
            finally
            {
                ReturnIdSet(seen);
            }
            members.Sort(order ?? System.StringComparer.Ordinal);
            return members;
        }

        private Membership BuildMembership(string container)
        {
            var ids = RentIdSet();
            try
            {
                Include(authoredEntriesByContainer);
                Include(virtualEntriesByContainer);
                if (AttachedUserClient is { } user)
                    Include(user.virtualEntriesByContainer);
                Include(saveEntriesByContainer);
                Include(sessionEntriesByContainer);
                Include(userSource.userEntriesByContainer);
                if (ids.Count == 0)
                    return Membership.Empty;
                var live = new List<string>(ids.Count);
                foreach (string id in ids)
                    if (MemberVisible(container, id, null))
                        live.Add(id);
                live.Sort(System.StringComparer.Ordinal);
                return new Membership(live);
            }
            finally
            {
                ReturnIdSet(ids);
            }

            void Include(Dictionary<string, HashSet<string>> map)
            {
                if (map.TryGetValue(container, out var entries))
                    ids.UnionWith(entries);
            }
        }

        private void CollectLiveMembers(
            Dictionary<string, HashSet<string>> byContainer,
            string containerValueId,
            HashSet<string> seen,
            List<string> members,
            NeoValueOwnership? indexOwnership = null)
        {
            if (!byContainer.TryGetValue(containerValueId, out var candidates))
                return;
            foreach (var memberId in candidates)
            {
                // Read the store index as it will stand after commit. A live
                // row can leave a collection without being deleted.
                if (indexOwnership is { } ownership
                    && candidateReadPlan?.Rows.TryGetValue((ownership, memberId), out var staged) == true
                    && staged?.containerId != containerValueId)
                    continue;
                if (!seen.Add(memberId))
                    continue;
                var effective = ResolveValueRow(memberId);
                if (effective is null)
                    continue;
                if (effective.IsRemoved)
                    continue;
                // A null stamp normally inherits authored membership. An explicit
                // layer removal masks it until the script reattaches or retires the row.
                if (effective.containerId is null && (candidateReadPlan?.DetachedObjects?.ContainsKey(memberId) == true
                    || ActiveScriptContext?.allocationTracker.DetachedStore(memberId) is not null))
                    continue;
                if (effective.containerId is not null && effective.containerId != containerValueId)
                    continue;
                members.Add(memberId);
            }
        }

        /// <summary>Raw overlay resolution (session → save → authored) WITHOUT
        /// tombstone fallthrough — a tombstone row is returned as-is so callers
        /// can distinguish "explicitly removed" from "absent".</summary>
        internal MemberValue? ResolveValueRow(string valueId)
        {
            NeoValueNode? node = null;
            var value = ReadValue(valueId, ref node);
            if (value is not ObjectMemberValue { tileView: { } view })
                return value;
            var range = view.ViewRange!;
            if (!ReferenceEquals(range.Row, ResolveValueRow(range.Row.id)))
            {
                if (!TryTileAddress(valueId, out var address))
                    return null;
                range = address.range;
            }
            string type = range.TypeAt(view.Cell);
            if (type.Length == 0)
                return null;
            if (type == view.AssetClassId)
                return value;
            TileView(range, view.Cell);
            return ReadValue(valueId, ref node);
        }

        /// <summary>Moves whenever any partition loads or unloads.</summary>
        internal int ValuePartitionEpoch => data.valuesEpoch;

        /// <summary>
        /// Notifies subscribers bound to a member row's CONTAINER that its
        /// membership changed (a member row was added, moved, restored, tombstoned,
        /// or dropped). Unordered containment never writes the container row
        /// itself, so this is the coarse invalidation signal container-bound
        /// consumers (spatial indexes, link renderers) key on.
        /// </summary>
        private void NotifyContainerMembershipChanged(
            NeoValueOwnership ownership,
            string memberValueId,
            NeoWritePlan? plan)
        {
            if (!TryResolveContainerIdForValueId(memberValueId, out string? containerId))
                return;
            RaiseContainerChanged(ownership, containerId!, plan);
        }

        // Bulk membership operations (Clear, whole-list assignment) suspend
        // per-member container notifications and flush one coalesced
        // notification per container when the scope disposes, so container
        // subscribers observe a single membership change per bulk edit.
        private int containerNotificationSuspensions;
        private List<(NeoValueOwnership ownership, string containerId, NeoWritePlan? plan)>
            pendingContainerNotifications = new();
        // The drained list, kept for the next flush; a flush nested in a
        // publish finds it taken and allocates its own.
        private List<(NeoValueOwnership ownership, string containerId, NeoWritePlan? plan)>? spareContainerNotifications;

        internal ContainerNotificationScope SuspendContainerNotifications()
        {
            containerNotificationSuspensions += 1;
            return new ContainerNotificationScope(this);
        }

        /// <summary>Flushes suspended container notifications; a struct, so a scope allocates nothing.</summary>
        internal readonly struct ContainerNotificationScope : System.IDisposable
        {
            private readonly NeoClient client;

            internal ContainerNotificationScope(NeoClient client)
            {
                this.client = client;
            }

            public void Dispose() => client.FlushContainerNotifications();
        }

        private void FlushContainerNotifications()
        {
            containerNotificationSuspensions -= 1;
            if (containerNotificationSuspensions > 0)
                return;
            if (pendingContainerNotifications.Count == 0)
                return;
            var pending = pendingContainerNotifications;
            pendingContainerNotifications = spareContainerNotifications ?? new();
            spareContainerNotifications = null;
            foreach (var (ownership, containerId, plan) in pending)
            {
                PublishWritableValueChange(ownership, containerId, plan);
            }
            pending.Clear();
            spareContainerNotifications = pending;
        }

        private void RaiseContainerChanged(NeoValueOwnership ownership, string containerId, NeoWritePlan? plan = null)
        {
            if (hasListenerSources)
            {
                pendingListenerChanges.Collections.Add((ownership, containerId));
                pendingListenerChanges.IsEmpty = false;
            }
            if (containerNotificationSuspensions > 0)
            {
                int index = pendingContainerNotifications.Count - 1;
                while (index >= 0
                    && (pendingContainerNotifications[index].ownership != ownership
                        || pendingContainerNotifications[index].containerId != containerId))
                {
                    index--;
                }
                if (index < 0)
                    pendingContainerNotifications.Add((ownership, containerId, plan));
                else if (!ReferenceEquals(pendingContainerNotifications[index].plan, plan))
                    // Another write changed the container too: it is not one plan's news.
                    pendingContainerNotifications[index] = (ownership, containerId, null);
                return;
            }
            PublishWritableValueChange(ownership, containerId, plan);
        }

        /// <summary>
        /// Resolves whether <paramref name="member"/> declares the
        /// unordered list kind, walking the <see cref="Member.extendsMemberId"/>
        /// override chain like other inherited member fields.
        /// </summary>
        internal bool IsUnorderedList(ListMember member)
        {
            return member.ListKind == NeoListKind.Unordered;
        }

        internal bool TryResolveLookupCollectionValueId(
            string collectionMemberId,
            string? collectionValueId,
            [NotNullWhen(true)] out string? valueId)
        {
            valueId = null;
            if (!TryGetMember(collectionMemberId, out Member? collectionMember))
            {
                return false;
            }

            valueId = ResolveLookupCollectionValueId(collectionMember, collectionValueId);
            return valueId is not null;
        }

        /// <summary>
        /// The store a lookup's collection value lives in. The lookup keeps
        /// its collection member and the collection's value node for this
        /// client's schema resolution, so a read looks neither id up again.
        /// False for an unbound reference: each selected row's store decides.
        /// </summary>
        internal bool TryGetLookupCollectionOwnership(LookupMember lookup, out NeoValueOwnership ownership)
        {
            if (lookup.collectionMemberId is null)
            {
                ownership = default;
                return false;
            }
            LookupCollectionTarget? target = lookup.collectionTarget;
            if (target is null || !ReferenceEquals(target.schemaResolution, SchemaResolution))
            {
                TryGetMember(lookup.collectionMemberId, out Member? collectionMember);
                lookup.collectionTarget = target = new LookupCollectionTarget(
                    SchemaResolution,
                    collectionMember,
                    lookup.CollectionValueId);
                RememberSchemaResolutionSite(lookup);
            }
            string? collectionId = target.collectionMember is null
                ? null
                : ResolveLookupCollectionValueId(target.collectionMember, target.collectionValueId);
            if (collectionId is null)
            {
                ownership = default;
                return false;
            }
            if (!ReferenceEquals(target.collectionId, collectionId))
            {
                target.collectionId = collectionId;
                target.node = null;
            }
            return TryGetValueOwnership(collectionId, ref target.node, out ownership);
        }

        private string? ResolveLookupCollectionValueId(
            Member collectionMember,
            string? collectionValueId)
        {
            if (collectionValueId is not null)
                return collectionValueId;
            if (collectionMember.Modifier == NeoMemberModifierKind.Static)
            {
                return TryResolveStaticBinding(
                    collectionMember.id,
                    out _,
                    out _,
                    out string? staticValueId)
                        ? staticValueId
                        : null;
            }
            // Stable-id overlay: the collection resolves by its authored id
            // (a save/session shadows that id in place), so there is no
            // override-map hop — fall through to the schema binding /
            // authored valueId.
            if (TryFindBoundValueIdForMember(collectionMember.id, out string? boundValueId))
            {
                return boundValueId;
            }
            return collectionMember.valueId;
        }

        private bool TryFindBoundValueIdForMember(
            string memberId,
            [NotNullWhen(true)] out string? valueId)
        {
            valueId = null;
            if (InfersCommittedParents)
                return TryFindIndexedLookupBinding(memberId, out valueId);
            var schemaKeys = new HashSet<string>();
            foreach (var schemaClass in data.classes.Values)
            {
                foreach (var pair in schemaClass.schema)
                {
                    if (pair.Value == memberId)
                    {
                        schemaKeys.Add(pair.Key);
                    }
                }
            }
            if (schemaKeys.Count == 0)
                return false;

            var candidates = new List<string>();
            AddBoundValueCandidates(sessionData.values.Values, schemaKeys, candidates);
            MaterializePlacedFields();
            AddBoundValueCandidates(saveData.values.Values, schemaKeys, candidates);
            AddBoundValueCandidates(userSource.userData.values.Values, schemaKeys, candidates);
            AddBoundValueCandidates(data.values.Values, schemaKeys, candidates);
            // Sparse instances keep their collection bindings in the replay graph,
            // even after a Save overlay adds entries without writing the parent.
            foreach (var id in PlacedVirtualIds())
                AddVirtualCandidate(id);
            if (AttachedUserClient is { } userClient)
                foreach (var id in userClient.PlacedVirtualIds())
                    AddVirtualCandidate(id);
            if (candidateReplay is not null)
                foreach (string id in candidateReplay.Placements.Keys)
                    AddVirtualCandidate(id);
            void AddVirtualCandidate(string id)
            {
                if (!TryResolveVirtualPlacement(id, out var placement) || placement.member.id != memberId)
                    return;
                if (ResolveValueRow(placement.parentValueId) is not ObjectMemberValue parent || parent.IsRemoved)
                    return;
                foreach (string key in schemaKeys)
                    if (ResolveClassChildRow(parent, key)?.id == id && !candidates.Contains(id))
                        candidates.Add(id);
            }

            foreach (var candidate in candidates)
            {
                if (valueId is null)
                {
                    valueId = candidate;
                    continue;
                }
                if (valueId != candidate)
                {
                    valueId = null;
                    return false;
                }
            }
            return valueId is not null;
        }

        private static void AddBoundValueCandidates(
            IEnumerable<MemberValue> rows,
            HashSet<string> schemaKeys,
            List<string> candidates)
        {
            foreach (var row in rows)
            {
                if (row is not ObjectMemberValue { HasPayload: true } obj)
                    continue;
                foreach (var key in schemaKeys)
                {
                    if (obj.StoredFieldId(key) is { } childValueId
                        && !candidates.Contains(childValueId))
                    {
                        candidates.Add(childValueId);
                    }
                }
            }
        }

        /// <summary>
        /// Looks up a previously-registered <see cref="NeoMember"/>
        /// by member id (and optional override-value id). Returns
        /// false when nothing is registered for the composed key.
        /// Callers typically reach for
        /// <see cref="NeoMember.Create"/> /
        /// <see cref="NeoMember.CreateWritable"/> instead — those check
        /// here automatically before constructing.
        /// </summary>
        internal bool TryGetNode(
            string memberId,
            string? overrideValueId,
            NeoValueOwnership ownership,
            [NotNullWhen(true)] out NeoMember? node)
        {
            return TryGetNode(new NeoNodeKey(memberId, overrideValueId, ownership), out node);
        }

        internal bool IsInCandidateReplay => candidateReplay is not null || replayAllocationScope is not null;

        /// <summary>
        /// Looks up a wrapper in the committed registry, ignoring any active
        /// candidate replay. Only meaningful for Asset-owned graphs, whose
        /// rows a candidate never overlays.
        /// </summary>
        internal bool TryGetCommittedNode(
            string memberId,
            string? overrideValueId,
            NeoValueOwnership ownership,
            [NotNullWhen(true)] out NeoMember? node) =>
            nodesInternal.TryGetValue(new NeoNodeKey(memberId, overrideValueId, ownership), out node);

        /// <summary>
        /// Creates a wrapper against the committed graph. Candidate overlays,
        /// the candidate node registry, and the replay allocation scope are
        /// suspended for the duration, so the wrapper and every child it
        /// materializes register persistently — exactly as the same read
        /// outside the replay would. Callers use this for Asset-owned graphs
        /// (e.g. an indexed asset List) so a replay reuses the one persistent
        /// wrapper instead of rebuilding it per candidate.
        /// </summary>
        internal T CreateCommittedNode<T>(System.Func<T> create) where T : NeoMember
        {
            CandidateReplay? candidate = candidateReplay;
            NeoWritePlan? readPlan = candidateReadPlan;
            ReplayAllocationScope? scope = replayAllocationScope;
            candidateReplay = null;
            candidateReadPlan = null;
            replayAllocationScope = null;
            try
            {
                return create();
            }
            finally
            {
                candidateReplay = candidate;
                candidateReadPlan = readPlan;
                replayAllocationScope = scope;
            }
        }

        /// <summary>Whether a candidate replay is active, so the nodes built now die with it.</summary>
        internal bool BuildsCandidateNodes => candidateReplay is not null;

        internal bool TryGetNode(NeoNodeKey registryKey, [NotNullWhen(true)] out NeoMember? node) =>
            (candidateReplay?.Nodes ?? nodesInternal).TryGetValue(registryKey, out node);

        internal bool TryGetNode(string memberId, string? overrideValueId, [NotNullWhen(true)] out NeoMember? node)
        {
            return TryGetNode(memberId, overrideValueId, NeoValueOwnership.Asset, out node);
        }

        /// <summary>
        /// Adds <paramref name="node"/> to the flat registry under the
        /// composed key (computed from the node's own
        /// <see cref="NeoMember.member"/>.id and
        /// <see cref="NeoMember.overrideValueId"/>). Called by the
        /// <see cref="NeoMember"/> base ctor at the end of
        /// construction; callers shouldn't need to call directly.
        /// Last-write-wins — direct <c>new NeoMemberXyz(…)</c>
        /// construction overrides any previously-cached instance for
        /// the same key. Another owner's text joins the first one instead.
        /// </summary>
        internal void RegisterNode(NeoMember node)
        {
            for (var scope = replayAllocationScope; scope is not null; scope = scope.Parent)
                scope.Nodes.Add(node);
            NeoNodeKey key = node.RegistryKey;
            var nodes = candidateReplay?.Nodes ?? nodesInternal;
            bool taken = nodes.TryGetValue(key, out var previous);
            bool beside = taken && node is NeoMemberString { OwnedByOne: true } && previous!.GetType() == node.GetType();
            if (!beside)
                nodes[key] = node;
            if (candidateReplay is not null)
                return;
            if (taken && !beside)
                UnindexNode(previous!);
            IndexNode(node);
        }

        /// <summary>
        /// Removes <paramref name="node"/> from the registry. Called
        /// by <see cref="NeoMember.Dispose"/>; idempotent — a key
        /// that's already absent (or that points at a different
        /// instance, e.g. a same-key replacement) is left alone.
        /// </summary>
        internal void UnregisterNode(NeoMember node)
        {
            NeoNodeKey key = node.RegistryKey;
            if (candidateReplay is not null)
            {
                if (candidateReplay.Nodes.TryGetValue(key, out NeoMember? candidate) && ReferenceEquals(candidate, node))
                    candidateReplay.Nodes.Remove(key);
                return;
            }
            // Only remove if the registered instance is the one we're
            // unregistering — guards against the "I disposed an
            // instance that was already replaced in the registry by a
            // newer ctor call for the same key" race.
            if (nodesInternal.TryGetValue(key, out var existing) && existing == node)
                nodesInternal.Remove(key);
            if (node.IsRegisteredWithClient)
                UnindexNode(node);
        }

        // Only a committed replacement of an existing scalar can move the
        // node revision without affecting a generated view's binding. A
        // partition change or a view leaving the registry also ends reuse.
        private long scalarReplacements;
        private long retiredViews;
        internal long GeneratedViewRevision => NodeRevision - scalarReplacements + retiredViews + ValuePartitionEpoch;

        internal bool TryGetGeneratedClassValue(string declarationId, string valueId,
            NeoValueOwnership ownership, [NotNullWhen(true)] out NeoGeneratedClassValue? value) =>
            TryGetGeneratedClassValue(new NeoNodeKey(declarationId, valueId, ownership), out value);

        /// <param name="registryKey">The value's node key.</param>
        internal bool TryGetGeneratedClassValue(NeoNodeKey registryKey,
            [NotNullWhen(true)] out NeoGeneratedClassValue? value)
        {
            var registry = candidateReplay?.GeneratedValues ?? generatedValuesInternal;
            return registry.TryGetValue(registryKey, out value);
        }

        internal TGenerated GetOrCreateGeneratedClassValue<TGenerated>(
            NeoMemberClass node,
            System.Func<TGenerated> create)
            where TGenerated : NeoGeneratedClassValue =>
            KeptGeneratedClassValue(node) as TGenerated
                ?? GetOrCreateGeneratedClassValue(node, create, static factory => factory());

        internal TGenerated GetOrCreateGeneratedClassValue<TGenerated>(
            NeoMemberClass node,
            System.Func<NeoClient, NeoMemberClass, TGenerated> create)
            where TGenerated : NeoGeneratedClassValue =>
            KeptGeneratedClassValue(node) as TGenerated
                ?? GetOrCreateGeneratedClassValue(node, (Client: this, Node: node, Create: create),
                    static state => state.Create(state.Client, state.Node));

        // A list indexer or Class member reads one node's view again, so the
        // node keeps the view the registry gave it rather than hashing its
        // registry key on every read.
        private NeoGeneratedClassValue? KeptGeneratedClassValue(NeoMemberClass node) =>
            candidateReplay is null && node.keptGeneratedValue is { } value
                && node.keptGeneration == value.RegistryGeneration
                ? value
                : null;

        private static void KeepGeneratedClassValue(NeoMemberClass node, NeoGeneratedClassValue generated)
        {
            node.keptGeneratedValue = generated;
            node.keptGeneration = generated.RegistryGeneration;
        }

        private TGenerated GetOrCreateGeneratedClassValue<TGenerated, TState>(
            NeoMemberClass node, TState state, System.Func<TState, TGenerated> create)
            where TGenerated : NeoGeneratedClassValue
        {
            NeoNodeKey key = node.RegistryKey;
            var registry = candidateReplay?.GeneratedValues ?? generatedValuesInternal;
            bool committed = ReferenceEquals(registry, generatedValuesInternal);
            if (registry.TryGetValue(key, out var existing))
            {
                if (existing is TGenerated match)
                {
                    if (committed)
                        KeepGeneratedClassValue(node, match);
                    return match;
                }
                existing.Dispose();
            }

            // A generic class's row read through another type's factory, such
            // as an abstract base's, is its own closed construction, which
            // registers itself under this key.
            if (NeoGeneratedTypesSupport.CreateGenericClassValue(this, node, typeof(TGenerated)) is TGenerated construction)
                return construction;
            TGenerated generated = create(state);
            registry[key] = generated;
            if (committed)
            {
                IndexGeneratedClassValue(generated);
                KeepGeneratedClassValue(node, generated);
            }
            return generated;
        }

        private void IndexGeneratedClassValue(NeoGeneratedClassValue generated)
        {
            if (generated.valueId is not string valueId)
                return;
            MarkViews(valueId);
            if (!generatedValuesByValueId.TryGetValue(valueId, out object? wrappers))
                generatedValuesByValueId[valueId] = generated;
            else if (wrappers is HashSet<NeoGeneratedClassValue> set)
                set.Add(generated);
            else if (!ReferenceEquals(wrappers, generated))
                generatedValuesByValueId[valueId] = NeoCollections.Pair<NeoGeneratedClassValue>((NeoGeneratedClassValue)wrappers, generated, NeoScript.NSGetterEvaluator.ReferenceEqualityComparer.Instance);
        }

        private void UnindexGeneratedClassValue(NeoGeneratedClassValue generated)
        {
            if (generated.valueId is not string valueId
                || !generatedValuesByValueId.TryGetValue(valueId, out object? wrappers))
                return;
            if (wrappers is HashSet<NeoGeneratedClassValue> set)
            {
                if (set.Remove(generated) && set.Count == 0)
                    generatedValuesByValueId.Remove(valueId);
            }
            else if (ReferenceEquals(wrappers, generated))
            {
                generatedValuesByValueId.Remove(valueId);
            }
        }

        internal void RegisterGeneratedClassValue(
            NeoGeneratedClassValue generated,
            NeoMemberClass node) =>
            RegisterGeneratedClassValue(generated, node.RegistryKey);

        /// <param name="key">The <see cref="NeoMember.RegistryKey"/> of the view's node, built or not.</param>
        internal void RegisterGeneratedClassValue(
            NeoGeneratedClassValue generated,
            NeoNodeKey key)
        {
            var registry = candidateReplay?.GeneratedValues ?? generatedValuesInternal;
            if (registry.TryGetValue(key, out var existing)
                && !ReferenceEquals(existing, generated))
            {
                existing.Dispose();
            }
            registry[key] = generated;
            if (ReferenceEquals(registry, generatedValuesInternal))
            {
                IndexGeneratedClassValue(generated);
            }
        }

        /// <summary>Registers <paramref name="generated"/> unless its key already has a view.</summary>
        internal void ClaimGeneratedClassValue(
            NeoGeneratedClassValue generated,
            NeoMemberClass node)
        {
            var registry = candidateReplay?.GeneratedValues ?? generatedValuesInternal;
            if (registry.TryAdd(node.RegistryKey, generated)
                && ReferenceEquals(registry, generatedValuesInternal))
            {
                IndexGeneratedClassValue(generated);
            }
        }

        internal void UnregisterGeneratedClassValue(NeoGeneratedClassValue generated, NeoMemberClass node) =>
            UnregisterGeneratedClassValue(generated, node.RegistryKey);

        internal void UnregisterGeneratedClassValue(NeoGeneratedClassValue generated, NeoNodeKey key)
        {
            var registry = candidateReplay?.GeneratedValues ?? generatedValuesInternal;
            if (registry.TryGetValue(key, out var existing)
                && ReferenceEquals(existing, generated))
            {
                registry.Remove(key);
                if (ReferenceEquals(registry, generatedValuesInternal))
                {
                    generated.RegistryGeneration++;
                    retiredViews++;
                    UnindexGeneratedClassValue(generated);
                }
            }
        }

        /// <summary>
        /// Registers the project-specific generated class factories used by
        /// relation-backed runtime features that resolve class defaults or
        /// optional instance overrides without a generated lookup member.
        /// Generated project constructors call this once before constructing
        /// their root wrappers.
        /// </summary>
        public void RegisterGeneratedClassFactories(
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>
                readOnlyFactories,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>
                writableFactories)
        {
            if (readOnlyFactories is null)
            {
                throw new System.ArgumentNullException(nameof(readOnlyFactories));
            }
            if (writableFactories is null)
            {
                throw new System.ArgumentNullException(nameof(writableFactories));
            }
            if (readOnlyFactories.Count == 0
                && writableFactories.Count == 0
                && generatedReadOnlyClassFactories is not null)
            {
                return;
            }
            generatedReadOnlyClassFactories = readOnlyFactories;
            generatedWritableClassFactories = writableFactories;
        }

        internal (NeoGeneratedTypesSupport.ReadOnlyClassFactory? Create, NeoGeneratedTypesSupport.WritableClassFactory? CreateWritable)
            ClassFactories(System.Type type)
        {
            if (HasGeneratedClassFactories && TypeArguments.TryGetId(type, out var kind, out string id)
                && kind == MemberKind.Class && generatedReadOnlyClassFactories!.TryGetValue(id, out var create))
            {
                generatedWritableClassFactories!.TryGetValue(id, out var writable);
                return (create, writable);
            }
            return NeoGeneratedTypesSupport.RegisteredClassFactories(type);
        }

        internal bool HasGeneratedClassFactories => generatedReadOnlyClassFactories is not null
            && generatedWritableClassFactories is not null;

        internal NeoGeneratedClassValue? ResolveRegisteredGeneratedClassValue(
            string valueId,
            NeoValueOwnership? ownership = null,
            NeoGeneratedTypesSupport.InterfaceResolver? interfaceResolver = null)
        {
            if (string.IsNullOrWhiteSpace(valueId))
                return null;
            EnsureGeneratedClassFactoriesRegistered();
            return NeoGeneratedTypesSupport.ResolveClassValue(
                    this,
                    valueId,
                    generatedReadOnlyClassFactories!,
                    generatedWritableClassFactories!,
                    ownership,
                    interfaceResolver)
                as NeoGeneratedClassValue;
        }

        /// <summary>
        /// P113 §6. Builds <paramref name="node"/>'s row through the factory
        /// its class registered: the writable family for a writable node the
        /// caller may write through, and the read-only family otherwise.
        /// Null when the class has no factory, as an open generic class has none.
        /// </summary>
        internal NeoGeneratedClassValue? CreateRegisteredGeneratedClassValue(NeoMemberClass node, bool readOnly)
        {
            EnsureGeneratedClassFactoriesRegistered();
            string factoryId = node.GeneratedClassId;
            if (!readOnly
                && node is NeoMemberClassWritable writable
                && generatedWritableClassFactories!.TryGetValue(factoryId, out var writableFactory))
            {
                return writableFactory(this, writable) as NeoGeneratedClassValue;
            }
            return generatedReadOnlyClassFactories!.TryGetValue(factoryId, out var readOnlyFactory)
                ? readOnlyFactory(this, node) as NeoGeneratedClassValue
                : null;
        }

        internal NeoGeneratedClassValue? ResolveRegisteredGeneratedAsset(
            string assetClassId,
            string? assetValueId,
            NeoValueOwnership? ownership = null)
        {
            if (string.IsNullOrWhiteSpace(assetClassId))
                return null;
            EnsureGeneratedClassFactoriesRegistered();
            NeoGeneratedClassValue? generated = string.IsNullOrWhiteSpace(assetValueId)
                ? NeoGeneratedTypesSupport.CreateReadOnlyClassDefault(
                    this,
                    assetClassId,
                    generatedReadOnlyClassFactories!)
                : ResolveRegisteredGeneratedClassValue(assetValueId!, ownership);
            if (generated is null)
                return null;
            return ClassExtendsClass(generated.classId, assetClassId) ? generated : null;
        }

        private void EnsureGeneratedClassFactoriesRegistered()
        {
            if (generatedReadOnlyClassFactories is not null
                && generatedWritableClassFactories is not null)
            {
                return;
            }
            throw new System.InvalidOperationException(
                "Generated class factories are not registered on this NeoClient. "
                    + "Construct the generated project facade before using relation-backed runtime queries.");
        }

        private bool ClassExtendsClass(string? classId, string expectedClassId)
        {
            var visited = new HashSet<string>(System.StringComparer.Ordinal);
            string? cursor = classId;
            while (!string.IsNullOrWhiteSpace(cursor) && visited.Add(cursor!))
            {
                if (string.Equals(cursor, expectedClassId, System.StringComparison.Ordinal))
                {
                    return true;
                }
                cursor = data.classes.TryGetValue(cursor!, out NeoSchemaClass? schemaClass)
                    ? schemaClass.extendsClassId
                    : null;
            }
            return false;
        }

        public void RegisterNativeFunctionInvokers(
            IReadOnlyDictionary<string, NeoNativeFunctionInvoker> invokers)
        {
            nativeFunctionInvokers = invokers;
        }

        public void RegisterDeferredNativeFunctionInvokers(
            IReadOnlyDictionary<string, NeoDeferredNativeFunctionInvoker> invokers)
        {
            deferredNativeFunctionInvokers = invokers;
        }

        /// <param name="ownsArguments">
        /// Whether <paramref name="args"/> is the caller's own scratch array,
        /// which the arguments are then prepared in place in.
        /// </param>
        internal object? InvokeNativeFunction(
            string memberId,
            object? receiver,
            object?[] args,
            bool ownsArguments = false)
        {
            ResolvedNativeFunction function = ResolveNativeFunction(memberId);
            return InvokeNativeFunction(
                function,
                receiver,
                args,
                function.defaultTypeArguments,
                ownsArguments);
        }

        /// <inheritdoc cref="InvokeNativeFunction(string, object?, object?[], bool)"/>
        /// <param name="typeArguments">A generic Function's type arguments, which its invoker receives.</param>
        internal object? InvokeNativeFunction(
            ResolvedNativeFunction function,
            object? receiver,
            object?[] args,
            Json.TypeInfo[]? typeArguments,
            bool ownsArguments = false)
        {
            if (isReplayingVirtualInstance)
                hostInvocations++;
            // Native code reads rows through views, which observe pending
            // collections themselves (NeoMember.ObserveScriptWrites).
            CommitScriptRows();
            string memberId = function.memberId;
            FunctionMember member = function.signature;
            object?[] preparedArgs = PrepareNativeFunctionInvocation(
                function,
                receiver,
                args,
                typeArguments,
                expectedDeferred: false,
                inPlace: ownsArguments);
            ValidateNativeFunctionReceiver(member, receiver);
            if (nativeFunctionInvokers is null)
            {
                throw new NeoScript.NativeFunctionDelegateUnavailableError(
                    "Native Function invocation requires constructing the generated ProjectNeo client wrapper before evaluating NeoScript.");
            }
            if (!function.TryGetInvoker(nativeFunctionInvokers, out var invoker))
            {
                throw new NeoScript.NativeFunctionDelegateUnavailableError(
                    $"No native Function invoker is registered for member '{memberId}'.");
            }
            try
            {
                object? result = InEffectCapture()
                    ? InvokeNativeOutsideEffectCapture(member, invoker, receiver, preparedArgs, typeArguments)
                    : NormalizeNativeFunctionReturn(member.returnTypeInfo, invoker(this, receiver, preparedArgs, typeArguments));
                for (int i = 0; i < preparedArgs.Length; i++)
                {
                    if (preparedArgs[i] is NeoOutArgument { NativeTarget: { } target } output)
                    {
                        Json.TypeInfo parameterType = typeArguments is null ? member.argumentTypes[i]
                            : NeoScript.NeoFunctionTypeArguments.BindArgument(member.argumentTypes[i], typeArguments);
                        target.Write(NormalizeNativeFunctionReturn(parameterType, output.Value));
                    }
                }
                return result;
            }
            catch (NeoScript.NeoScriptException error)
            {
                throw error.ForNativeReentry();
            }
        }

        // What native code reads is never an effect's dependency (P97 §2.2).
        private object? InvokeNativeOutsideEffectCapture(
            FunctionMember member,
            NeoNativeFunctionInvoker invoker,
            object? receiver,
            object?[] preparedArgs,
            Json.TypeInfo[]? typeArguments)
        {
            IdBuffer? capture = getterReadCapture;
            // The run's own reads and node dependencies are suspended with
            // its full reads.
            bool edges = captureEdges;
            List<DependencyEdge>? deps = getterDepCapture;
            getterReadCapture = null;
            captureEdges = false;
            getterDepCapture = null;
            try
            {
                return NormalizeNativeFunctionReturn(
                    member.returnTypeInfo,
                    invoker(this, receiver, preparedArgs, typeArguments));
            }
            finally
            {
                getterReadCapture = capture;
                captureEdges = edges;
                getterDepCapture = deps;
            }
        }

        /// <summary>
        /// Invokes a deferred native Function directly from generated C# and
        /// completes when its handler calls <see cref="NeoDeferredFunction.Complete"/>.
        /// </summary>
        /// <param name="typeArguments">A generic Function's type arguments; null takes its defaults.</param>
        public Task InvokeDeferredNativeFunction(
            string memberId,
            object? receiver,
            object?[] args,
            Json.TypeInfo[]? typeArguments = null)
        {
            var completion = new TaskCompletionSource<object?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            NeoDeferredFunctionBase? deferred = null;
            try
            {
                deferred = StartDeferredNativeFunctionCore(
                    memberId,
                    receiver,
                    args,
                    typeArguments,
                    complete: value =>
                    {
                        RemoveDirectDeferredFunction(deferred);
                        completion.TrySetResult(value);
                    },
                    fail: exception =>
                    {
                        RemoveDirectDeferredFunction(deferred);
                        completion.TrySetException(exception);
                    },
                    invokerReturned: static () => { },
                    dispose: _ =>
                    {
                        RemoveDirectDeferredFunction(deferred);
                        completion.TrySetCanceled();
                    },
                    normalizeReturnValue: false,
                    captureInvokerException: true);
                TrackDirectDeferredFunction(deferred);
            }
            catch (System.Exception exception)
            {
                completion.TrySetException(exception);
            }
            return completion.Task;
        }

        /// <summary>
        /// Invokes a non-void deferred native Function directly from generated
        /// C# and returns its eventual typed result.
        /// </summary>
        /// <param name="typeArguments">A generic Function's type arguments; null takes its defaults.</param>
        public Task<T> InvokeDeferredNativeFunction<T>(
            string memberId,
            object? receiver,
            object?[] args,
            Json.TypeInfo[]? typeArguments = null)
        {
            var completion = new TaskCompletionSource<T>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            NeoDeferredFunctionBase? deferred = null;
            try
            {
                deferred = StartDeferredNativeFunctionCore(
                    memberId,
                    receiver,
                    args,
                    typeArguments,
                    complete: value =>
                    {
                        RemoveDirectDeferredFunction(deferred);
                        if (value is T typedValue)
                        {
                            completion.TrySetResult(typedValue);
                            return;
                        }
                        if (value is null)
                        {
                            completion.TrySetResult(default!);
                            return;
                        }
                        completion.TrySetException(
                            new NeoDeferredFunctionRuntimeError(
                                $"Deferred Function '{memberId}' completed with {NeoDiagnostic.NameOf(value)}, expected {NeoDiagnostic.NameOf(typeof(T))}."));
                    },
                    fail: exception =>
                    {
                        RemoveDirectDeferredFunction(deferred);
                        completion.TrySetException(exception);
                    },
                    invokerReturned: static () => { },
                    dispose: _ =>
                    {
                        RemoveDirectDeferredFunction(deferred);
                        completion.TrySetCanceled();
                    },
                    normalizeReturnValue: false,
                    captureInvokerException: true);
                TrackDirectDeferredFunction(deferred);
            }
            catch (System.Exception exception)
            {
                completion.TrySetException(exception);
            }
            return completion.Task;
        }

        internal NeoDeferredFunctionBase StartDeferredNativeFunction(
            string memberId,
            object? receiver,
            object?[] args,
            Json.TypeInfo[]? typeArguments,
            System.Action<object?> complete,
            System.Action<System.Exception> fail,
            System.Action invokerReturned,
            System.Action<string>? dispose = null)
        {
            return StartDeferredNativeFunctionCore(
                memberId,
                receiver,
                args,
                typeArguments,
                complete,
                fail,
                invokerReturned,
                dispose,
                normalizeReturnValue: true,
                captureInvokerException: false);
        }

        /// <param name="typeArguments">A generic Function's type arguments; null takes its defaults.</param>
        private NeoDeferredFunctionBase StartDeferredNativeFunctionCore(
            string memberId,
            object? receiver,
            object?[] args,
            Json.TypeInfo[]? typeArguments,
            System.Action<object?> complete,
            System.Action<System.Exception> fail,
            System.Action invokerReturned,
            System.Action<string>? dispose,
            bool normalizeReturnValue,
            bool captureInvokerException)
        {
            CommitScriptRows();
            ResolvedNativeFunction function = ResolveNativeFunction(memberId);
            FunctionMember member = function.signature;
            object?[] preparedArgs = PrepareNativeFunctionInvocation(
                function,
                receiver,
                args,
                typeArguments,
                expectedDeferred: true,
                inPlace: false);
            ValidateNativeFunctionReceiver(member, receiver);
            if (deferredNativeFunctionInvokers is null)
            {
                throw new NeoScript.NativeFunctionDelegateUnavailableError(
                    "Deferred native Function invocation requires constructing the generated ProjectNeo client wrapper before evaluating NeoScript.");
            }
            if (!deferredNativeFunctionInvokers.TryGetValue(memberId, out var invoker))
            {
                throw new NeoScript.NativeFunctionDelegateUnavailableError(
                    $"No deferred native Function invoker is registered for member '{memberId}'.");
            }

            System.Action<object?> completeResult = normalizeReturnValue
                ? value => complete(NormalizeNativeFunctionReturn(member.returnTypeInfo, value))
                : complete;
            NeoDeferredFunctionBase deferred = member.returnTypeInfo is VoidTypeInfo
                ? new NeoDeferredFunction(memberId, member.name, completeResult, fail, dispose)
                : CreateTypedDeferredFunction(member, completeResult, fail, dispose);
            try
            {
                invoker(this, receiver, preparedArgs, typeArguments ?? function.defaultTypeArguments, deferred);
            }
            catch (System.Exception exception)
            {
                if (!captureInvokerException)
                {
                    if (exception is NeoScript.NeoScriptException scriptFailure)
                        throw scriptFailure.ForNativeReentry();
                    throw;
                }
                if (deferred.Pending)
                {
                    deferred.Fail(exception);
                }
            }
            finally
            {
                invokerReturned();
            }
            return deferred;
        }

        private static void ValidateNativeFunctionReceiver(
            FunctionMember member,
            object? receiver)
        {
            if (member.Modifier == NeoMemberModifierKind.Static)
            {
                if (receiver is not null)
                {
                    throw new NeoScript.NSGetterRuntimeError(
                        $"Static Function '{member.name}' must be invoked without an instance receiver.");
                }
                return;
            }
            if (receiver is null)
            {
                throw new NeoScript.NSGetterRuntimeError(
                    $"Cannot invoke instance Function '{member.name}' on a null receiver.");
            }
        }

        /// <summary>
        /// A native Function's effective signature, with the names its
        /// failures report. A call site resolves it once per schema.
        /// </summary>
        internal sealed class ResolvedNativeFunction
        {
            /// <summary>The <see cref="SchemaResolution"/> this was resolved under.</summary>
            internal readonly object schemaResolution;
            internal readonly string memberId;
            /// <summary>The member <see cref="memberId"/> names, which may override <see cref="signature"/>.</summary>
            internal readonly Member? member;
            /// <summary>The name of <see cref="member"/>, or of the signature when the schema has no such member.</summary>
            internal readonly string name;
            internal readonly FunctionMember signature;
            /// <summary>#2410. The nearest override's own parameter names, or null to use the signature's.</summary>
            private readonly string[]? argumentNames;
            /// <summary>Whether a platform intrinsic (a cell pattern or grid query) may answer the call instead of its invoker.</summary>
            internal readonly bool intrinsic;
            internal readonly (bool tile, bool link, string operation) layerMethod;
            internal readonly bool gridQuery;
            /// <summary>The type arguments of a call that supplies none, or null when a parameter has no default (P110 §5).</summary>
            internal readonly Json.TypeInfo[]? defaultTypeArguments;
            // The invoker found in invokerTable. Written before the table and
            // read after it, so a matching table always pairs with its invoker.
            private NeoNativeFunctionInvoker? invoker;
            private IReadOnlyDictionary<string, NeoNativeFunctionInvoker>? invokerTable;

            internal ResolvedNativeFunction(
                object schemaResolution,
                string memberId,
                Member? member,
                FunctionMember signature,
                string[]? argumentNames)
            {
                this.schemaResolution = schemaResolution;
                this.memberId = memberId;
                this.member = member;
                name = member?.name ?? signature.name;
                this.signature = signature;
                this.argumentNames = argumentNames;
                intrinsic = memberId.StartsWith("system_", System.StringComparison.Ordinal);
                if (intrinsic)
                {
                    layerMethod = NeoWorldLayerRuntime.Resolve(memberId);
                    gridQuery = NeoScriptGridQueries.Handles(memberId);
                }
                defaultTypeArguments = NeoScript.NeoFunctionTypeArguments.Defaults(signature.genericParams);
            }

            internal bool TryGetInvoker(
                IReadOnlyDictionary<string, NeoNativeFunctionInvoker> table,
                [NotNullWhen(true)] out NeoNativeFunctionInvoker? found)
            {
                if (ReferenceEquals(invokerTable, table))
                {
                    found = invoker!;
                    return true;
                }
                if (!table.TryGetValue(memberId, out found))
                    return false;
                invoker = found;
                invokerTable = table;
                return true;
            }

            /// <summary>The parameter's name as the called override declares it.</summary>
            internal string ParameterName(int index) =>
                argumentNames?[index] ?? signature.argumentTypes[index].name;

            internal string ArgumentSubject(int index) =>
                $"argument {index} '{ParameterName(index)}' of Function '{name}' ({memberId})";
        }

        internal bool TryResolveNativeFunction(
            string memberId,
            [NotNullWhen(true)] out ResolvedNativeFunction? function)
        {
            if (!TryResolveFunctionMember(memberId, out FunctionMember? signature, out string[]? argumentNames))
            {
                function = null;
                return false;
            }
            data.members.TryGetValue(memberId, out Member? effectiveMember);
            function = new ResolvedNativeFunction(SchemaResolution, memberId, effectiveMember, signature, argumentNames);
            return true;
        }

        internal ResolvedNativeFunction ResolveNativeFunction(string memberId)
        {
            if (!TryResolveNativeFunction(memberId, out ResolvedNativeFunction? function))
            {
                throw new NeoScript.NSGetterRuntimeError(
                    $"Function '{memberId}' has no effective native signature; its override chain or compiled call IR is stale/corrupt.");
            }
            return function;
        }

        /// <summary>The prepared arguments: <paramref name="args"/> itself when <paramref name="inPlace"/>.</summary>
        private object?[] PrepareNativeFunctionInvocation(
            ResolvedNativeFunction function,
            object? receiver,
            object?[]? args,
            Json.TypeInfo[]? typeArguments,
            bool expectedDeferred,
            bool inPlace)
        {
            string memberId = function.memberId;
            string functionName = function.name;
            FunctionMember signature = function.signature;
            bool actualDeferred =
                signature.Dispatch == NeoFunctionDispatchKind.Asynchronous;
            if (actualDeferred != expectedDeferred)
            {
                string expected = expectedDeferred ? "deferred" : "immediate";
                string actual = actualDeferred ? "deferred" : "immediate";
                string message =
                    $"Function '{functionName}' ({memberId}) deferred-mode mismatch: " +
                    $"the call path requires {expected}, but its effective signature is {actual}; " +
                    "compiled call IR is stale/corrupt.";
                if (actualDeferred)
                {
                    throw new NeoDeferredFunctionRuntimeError(message);
                }
                throw new NeoScript.NSGetterRuntimeError(message);
            }

            object?[] sourceArgs = args ?? System.Array.Empty<object?>();
            if (sourceArgs.Length != signature.argumentTypes.Length)
            {
                throw new NeoScript.NSGetterRuntimeError(
                    $"Function '{functionName}' ({memberId}) expects " +
                    $"{signature.argumentTypes.Length} arguments but received {sourceArgs.Length}; " +
                    "compiled call IR or caller is stale/corrupt.");
            }

            if (sourceArgs.Length == 0)
                return sourceArgs;

            object?[] preparedArgs = inPlace ? sourceArgs : new object?[sourceArgs.Length];
            for (int i = 0; i < sourceArgs.Length; i++)
            {
                FunctionArgumentTypeInfo argument = signature.argumentTypes[i];
                object? source = sourceArgs[i];
                if (argument.mode == NeoParameterModeKind.Out)
                {
                    if (expectedDeferred)
                        throw new NeoScript.NSGetterRuntimeError("A deferred native function cannot have out parameters.");
                    preparedArgs[i] = source switch
                    {
                        NeoScript.NeoOutReference reference => new NeoOutArgument { NativeTarget = reference },
                        NeoOutArgument host => host,
                        _ => throw new NeoScript.NSGetterRuntimeError($"Parameter '{function.ParameterName(i)}' requires an out argument."),
                    };
                    continue;
                }
                object? primitive = PrepareNativePrimitive(source, argument.type);
                if (!ReferenceEquals(primitive, NotNativePrimitive))
                {
                    // In place, an argument that prepares to itself stores
                    // nothing, so it skips the write barrier.
                    if (!ReferenceEquals(preparedArgs[i], primitive))
                        preparedArgs[i] = primitive;
                    continue;
                }
                var subject = NeoScriptValueMarshaller.ValueSubject.NativeArgument(function, i);
                try
                {
                    if (argument.type is MemberKind.Interface or MemberKind.Object
                        || NeoScript.NSGetterEvaluator.UnwrapComparer(source) is not null)
                    {
                        var context = CreateGetterContext(NeoValueOwnership.Session);
                        context.BindThis(receiver);
                        context.BindFunctionTypeArguments(typeArguments ?? function.defaultTypeArguments);
                        var declared = NeoScript.NSGetterEvaluator.CloseContextType(argument, context);
                        object? normalized = NeoScriptValueMarshaller.NormalizeResolved(this, context.valueOwnership,
                            source, declared, context, subject);
                        preparedArgs[i] = NeoGeneratedTypesSupport.GeneratedResult(normalized, declared, context);
                        continue;
                    }
                    NeoScriptValueMarshaller.ValidateRuntimeValue(
                        this,
                        source,
                        argument,
                        subject);
                    object? prepared = NormalizeNativeFunctionArgument(
                        source,
                        argument,
                        subject);
                    // Validation reads only the value, so an argument
                    // normalization kept has already passed it.
                    if (!ReferenceEquals(prepared, source))
                    {
                        NeoScriptValueMarshaller.ValidateRuntimeValue(
                            this,
                            prepared,
                            argument,
                            subject);
                    }
                    if (!ReferenceEquals(preparedArgs[i], prepared))
                        preparedArgs[i] = prepared;
                }
                catch (System.Exception exception)
                {
                    throw new NeoScript.NSGetterRuntimeError(
                        $"Function '{functionName}' ({memberId}) argument {i} " +
                        $"'{function.ParameterName(i)}' is incompatible with declared {argument.type}; " +
                        "compiled call IR or caller is stale/corrupt: " +
                        exception.Message);
                }
            }
            return preparedArgs;
        }

        // Returned for an argument PrepareNativePrimitive leaves to the full
        // path, rather than through an out value: a byref reference store
        // pays a write barrier.
        private static readonly object NotNativePrimitive = new();

        // The usual argument: a primitive already of its declared kind, or a
        // whole number for an Int. It passes validation and normalizes to
        // itself or its int, so it skips both.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static object? PrepareNativePrimitive(object? value, MemberKind kind)
        {
            switch (kind)
            {
                case MemberKind.Bool:
                    return value is bool ? value : NotNativePrimitive;
                case MemberKind.String:
                    return value is string ? value : NotNativePrimitive;
                case MemberKind.Float:
                    return value is double number
                        && !double.IsNaN(number)
                        && !double.IsInfinity(number)
                        ? value
                        : NotNativePrimitive;
                case MemberKind.Int:
                    if (value is int)
                        return value;
                    if (value is double whole
                        && whole >= int.MinValue
                        && whole <= int.MaxValue
                        && (int)whole == whole)
                    {
                        return NeoNumbers.Box((int)whole);
                    }
                    return NotNativePrimitive;
                default:
                    return NotNativePrimitive;
            }
        }

        private object? NormalizeNativeFunctionArgument(
            object? value,
            FunctionArgumentTypeInfo typeInfo,
            NeoScriptValueMarshaller.ValueSubject subject)
        {
            if (value is null)
                return null;
            switch (typeInfo.type)
            {
                // An argument already in its native form passes through
                // rather than being boxed again.
                case MemberKind.Int:
                    return value is int ? value : NeoNumbers.Box(System.Convert.ToInt32(value));
                case MemberKind.Float:
                    return value is double ? value : System.Convert.ToDouble(value);
                case MemberKind.Decimal:
                    if (value is decimal decimalValue)
                    {
                        return NeoDecimalValues.Format(decimalValue);
                    }
                    if (value is double or float or int or long or short)
                    {
                        return NeoScript.NSGetterEvaluator.CoerceDecimalOperand(
                            value,
                            subject.ToString());
                    }
                    return value;
                case MemberKind.Enum when typeInfo.enumId == NeoPrimitiveConformance.NumberStylesEnumId:
                    return System.Convert.ToInt32(value);
                case MemberKind.Enum:
                    {
                        string[] optionIds = NormalizeNativeFunctionEnumArgument(
                            value,
                            subject);
                        if (typeInfo.required && optionIds.Length == 0)
                        {
                            throw new System.InvalidOperationException(
                                $"Required {subject} has no enum option id.");
                        }
                        return optionIds;
                    }
                case MemberKind.Sprite:
                    // NeoReadOnlySprite first: since P42 §4.1 a generated
                    // sprite property hands out the wrapper, and it carries
                    // the addressable pair directly — resolving it to a
                    // UnityEngine.Sprite only to reverse-resolve it back would
                    // throw for an unsynchronized asset and lose sliceIndex.
                    if (value is NeoReadOnlySprite spriteWrapper)
                    {
                        return NeoGeneratedTypesSupport.SpriteValue(this, spriteWrapper);
                    }
                    return value is Sprite sprite
                        ? NeoGeneratedTypesSupport.SpriteValue(this, sprite)
                        : value;
                case MemberKind.Audio:
                    return value is AudioClip audio
                        ? NeoGeneratedTypesSupport.AudioValue(this, audio)
                        : value;
                default:
                    return value;
            }
        }

        private static string[] NormalizeNativeFunctionEnumArgument(
            object value,
            NeoScriptValueMarshaller.ValueSubject subject)
        {
            if (value is string text)
                return new[] { text };
            string? optionId = NeoScriptValueMarshaller.EnumOptionId(value);
            if (optionId is not null)
                return new[] { optionId };
            if (value is not IEnumerable enumerable)
            {
                throw new System.InvalidOperationException(
                    $"{subject} must be an enum option or option-id collection.");
            }
            var result = new List<string>();
            foreach (object? entry in enumerable)
            {
                string? entryId = entry as string
                    ?? NeoScriptValueMarshaller.EnumOptionId(entry);
                if (entryId is null)
                {
                    throw new System.InvalidOperationException(
                        $"{subject} contains an entry without an enum option id.");
                }
                result.Add(entryId);
            }
            return result.ToArray();
        }

        internal void TrackDirectDeferredFunction(NeoDeferredFunctionBase deferred)
        {
            bool disposeImmediately = false;
            lock (activeDirectDeferredFunctionsLock)
            {
                if (isDisposed)
                {
                    disposeImmediately = deferred.Pending;
                }
                else if (deferred.Pending)
                {
                    activeDirectDeferredFunctions.Add(deferred);
                }
            }
            if (disposeImmediately)
            {
                deferred.DisposeFromOwner("NeoClient disposed");
            }
        }

        internal void RemoveDirectDeferredFunction(NeoDeferredFunctionBase? deferred)
        {
            if (deferred is null)
                return;
            lock (activeDirectDeferredFunctionsLock)
            {
                activeDirectDeferredFunctions.Remove(deferred);
            }
        }

        private object? NormalizeNativeFunctionReturn(
            Json.TypeInfo returnTypeInfo,
            object? value)
        {
            if (returnTypeInfo is VoidTypeInfo)
                return null;
            if (returnTypeInfo.type is MemberKind.Object or MemberKind.Interface)
            {
                var context = RentDirectFunctionContext(NeoValueOwnership.Session);
                object? result = null;
                try
                {
                    result = NeoScriptValueMarshaller.NormalizeResolved(this, context.valueOwnership, value, returnTypeInfo, context, "native return");
                    return result;
                }
                finally
                {
                    ReturnDirectFunctionContext(context, result);
                }
            }
            if (returnTypeInfo is EnumTypeInfo { enumId: NeoPrimitiveConformance.NumberStylesEnumId })
                return System.Convert.ToInt32(value);
            switch (returnTypeInfo.type)
            {
                case MemberKind.Vector2:
                    {
                        Vector2? vector = NeoGeneratedTypesSupport.ReadVector2Value(value);
                        return NormalizeVectorResult(
                            returnTypeInfo,
                            value,
                            vector,
                            v => NeoVectorValues.FromVector2(v));
                    }
                case MemberKind.Vector2Int:
                    {
                        Vector2Int? vector = NeoGeneratedTypesSupport.ReadVector2IntValue(value);
                        return NormalizeVectorResult(
                            returnTypeInfo,
                            value,
                            vector,
                            v => NeoVectorValues.FromVector2Int(v));
                    }
                case MemberKind.Vector3:
                    {
                        Vector3? vector = NeoGeneratedTypesSupport.ReadVector3Value(value);
                        return NormalizeVectorResult(
                            returnTypeInfo,
                            value,
                            vector,
                            v => NeoVectorValues.FromVector3(v));
                    }
                case MemberKind.Vector3Int:
                    {
                        Vector3Int? vector = NeoGeneratedTypesSupport.ReadVector3IntValue(value);
                        return NormalizeVectorResult(
                            returnTypeInfo,
                            value,
                            vector,
                            v => NeoVectorValues.FromVector3Int(v));
                    }
                case MemberKind.Color:
                    {
                        Color? color = NeoGeneratedTypesSupport.ReadColorValue(value);
                        return NormalizeVectorResult(
                            returnTypeInfo,
                            value,
                            color,
                            c => NeoColorValues.FromColor(c));
                    }
                case MemberKind.Float:
                    // NeoScript numbers travel as double; a float widens exactly.
                    return value is float single ? (double)single : value;
                case MemberKind.Decimal:
                    {
                        // Decimal values travel through the evaluator as canonical
                        // strings (specs/decimal-member.md §6.4); a native
                        // Function returning `decimal` normalizes to that form.
                        if (value is decimal decimalValue)
                        {
                            return NeoDecimalValues.Format(decimalValue);
                        }
                        if (value is string canonical)
                        {
                            return canonical;
                        }
                        if (value is null && !returnTypeInfo.required)
                        {
                            return null;
                        }
                        throw new NeoDeferredFunctionRuntimeError(
                            $"Native Function returned a value that could not be converted to {MemberKind.Decimal}.");
                    }
                default:
                    return value;
            }
        }

        private static object? NormalizeVectorResult<TVector>(
            Json.TypeInfo returnTypeInfo,
            object? rawValue,
            TVector? vector,
            System.Func<TVector, object> toRaw)
            where TVector : struct
        {
            if (vector.HasValue)
                return toRaw(vector.Value);
            if (rawValue is null && !returnTypeInfo.required)
                return null;
            string typeName = returnTypeInfo.type.ToString();
            throw new NeoDeferredFunctionRuntimeError(
                $"Native Function returned a value that could not be converted to {typeName}.");
        }

        internal bool IsNativeFunctionDeferred(string memberId)
        {
            return TryResolveFunctionMember(memberId, out var member)
                && member.Dispatch == NeoFunctionDispatchKind.Asynchronous;
        }

        private NeoDeferredFunctionBase CreateTypedDeferredFunction(
            FunctionMember member,
            System.Action<object?> complete,
            System.Action<System.Exception> fail,
            System.Action<string>? dispose = null)
        {
            return member.returnTypeInfo.type switch
            {
                MemberKind.Bool => new NeoDeferredFunction<bool>(member.id, member.name, complete, fail, dispose),
                MemberKind.Int => new NeoDeferredFunction<int>(member.id, member.name, complete, fail, dispose),
                MemberKind.Float => new NeoDeferredFunction<float>(member.id, member.name, complete, fail, dispose),
                MemberKind.String => new NeoDeferredFunction<string?>(member.id, member.name, complete, fail, dispose),
                MemberKind.Vector2 => new NeoDeferredFunction<Vector2>(member.id, member.name, complete, fail, dispose),
                MemberKind.Vector2Int => new NeoDeferredFunction<Vector2Int>(member.id, member.name, complete, fail, dispose),
                MemberKind.Vector3 => new NeoDeferredFunction<Vector3>(member.id, member.name, complete, fail, dispose),
                MemberKind.Vector3Int => new NeoDeferredFunction<Vector3Int>(member.id, member.name, complete, fail, dispose),
                MemberKind.Color => new NeoDeferredFunction<Color>(member.id, member.name, complete, fail, dispose),
                MemberKind.Decimal => new NeoDeferredFunction<decimal>(member.id, member.name, complete, fail, dispose),
                _ => new NeoDeferredFunction<object?>(member.id, member.name, complete, fail, dispose),
            };
        }

        internal bool TryResolveFunctionMember(
            string memberId,
            [NotNullWhen(true)] out FunctionMember? member) =>
            TryResolveFunctionMember(memberId, out member, out _);

        /// <summary>
        /// The declaring row's signature, and the nearest override's own
        /// parameter names (#2410), or null when no override renames them.
        /// </summary>
        internal bool TryResolveFunctionMember(
            string memberId,
            [NotNullWhen(true)] out FunctionMember? member,
            out string[]? argumentNames)
        {
            argumentNames = null;
            HashSet<string>? visited = null;
            string? currentId = memberId;
            while (!string.IsNullOrEmpty(currentId))
            {
                if (!data.members.TryGetValue(currentId!, out Member? current))
                {
                    break;
                }
                if (current is FunctionMember function
                    && function.returnTypeInfo is not null
                    && function.argumentTypes is not null)
                {
                    member = function;
                    return true;
                }
                argumentNames ??= (current as FunctionMember)?.argumentNames;
                // Most members resolve without a hop; only a hop needs the cycle guard.
                visited ??= new HashSet<string>();
                if (!visited.Add(currentId!))
                    break;
                currentId = current.extendsMemberId;
            }
            member = null;
            return false;
        }

        /// <summary>
        /// P43 §6.6.1 — fails closed on a malformed or orphaned constructor
        /// record. The class's ordered <c>constructorIds</c> and the record's
        /// own <c>classId</c> are two representations of one relationship, so
        /// both directions are checked: an id with no live record is an error,
        /// and so is a record whose class disowns it.
        ///
        /// <para>P49 §1.1 adds a second way for a class to own a record — its
        /// <c>requiredConstructorId</c> — so ownership is collected from both
        /// fields before the disowned-record sweep runs.</para>
        /// </summary>
        /// <summary>
        /// P127 §4.9. A variant or folder of a generic class binds each of
        /// the class's params to a closed type, and a variant binds them as
        /// its folder does; one of a non-generic class binds none.
        /// </summary>
        private void ValidateVariantTypeArguments()
        {
            var folders = new Dictionary<(string classId, string path), VariantFolderRecord>();
            foreach (VariantFolderRecord folder in data.variantFolders?.Values ?? (IEnumerable<VariantFolderRecord>)System.Array.Empty<VariantFolderRecord>())
            {
                if (VariantTypeArgumentsViolation(folder.classId, folder.typeArguments) is string violation)
                    throw new InvalidOperationException($"Variant folder '{folder.id}' {violation} {NeoProjectExportContract.RegenerateAction}");
                folders[(folder.classId, folder.path)] = folder;
            }
            foreach (VariantRecord variant in data.variants.Values)
            {
                if (VariantTypeArgumentsViolation(variant.classId, variant.typeArguments) is string violation)
                    throw new InvalidOperationException($"Variant '{variant.id}' {violation} {NeoProjectExportContract.RegenerateAction}");
                if (variant.folder is string path
                    && folders.TryGetValue((variant.classId, path), out VariantFolderRecord? folder)
                    && !NeoSemanticJson.MapsEqual(variant.typeArguments, folder.typeArguments))
                {
                    throw new InvalidOperationException(
                        $"Variant '{variant.id}' closes class '{variant.classId}' unlike its folder '{folder.id}'. {NeoProjectExportContract.RegenerateAction}");
                }
            }
        }

        private string? VariantTypeArgumentsViolation(string classId, Dictionary<string, TypeBinding>? typeArguments)
        {
            if (!TryGetClass(classId, out NeoSchemaClass? schemaClass))
                return typeArguments is null ? null : $"closes missing class '{classId}'.";
            List<GenericParamDeclaration>? genericParams = schemaClass.genericParams;
            if (genericParams is not { Count: > 0 })
                return typeArguments is null ? null : $"carries typeArguments, but class '{schemaClass.name}' declares no params.";
            if (typeArguments is null)
                return $"has no typeArguments, but class '{schemaClass.name}' is generic.";
            foreach (GenericParamDeclaration param in genericParams)
            {
                if (!typeArguments.ContainsKey(param.id))
                    return $"leaves param '{param.name}' ({param.id}) of class '{schemaClass.name}' unbound.";
            }
            foreach (string paramId in typeArguments.Keys)
            {
                if (!genericParams.Exists(param => param.id == paramId))
                    return $"binds '{paramId}', which class '{schemaClass.name}' doesn't declare.";
            }
            return null;
        }

        private void ValidateConstructorRecords()
        {
            var claimedByClass = new Dictionary<string, string>();
            foreach (var pair in data.classes)
            {
                NeoSchemaClass schemaClass = pair.Value;
                string[] constructorIds =
                    schemaClass.constructorIds ?? System.Array.Empty<string>();
                ClaimRequiredConstructor(
                    pair.Key,
                    schemaClass,
                    constructorIds,
                    claimedByClass);
                var seen = new HashSet<string>(System.StringComparer.Ordinal);
                var positionalSignatures =
                    new Dictionary<string, string>(System.StringComparer.Ordinal);
                foreach (string constructorId in constructorIds)
                {
                    if (string.IsNullOrEmpty(constructorId))
                    {
                        throw new InvalidOperationException(
                            $"Class '{schemaClass.name}' declares an empty constructor id.");
                    }
                    if (!seen.Add(constructorId))
                    {
                        throw new InvalidOperationException(
                            $"Class '{schemaClass.name}' lists constructor '{constructorId}' more than once.");
                    }
                    if (!TryGetConstructor(constructorId, out ConstructorRecord? record))
                    {
                        throw new InvalidOperationException(
                            $"Class '{schemaClass.name}' lists constructor '{constructorId}', which is missing from the export. Run `neo pull` and `neo export`.");
                    }
                    if (record!.classId != pair.Key)
                    {
                        throw new InvalidOperationException(
                            $"Constructor '{constructorId}' is listed by class '{schemaClass.name}' but names class '{record.classId}' as its owner.");
                    }
                    claimedByClass[constructorId] = pair.Key;

                    foreach (string signature in
                        ConstructorCallablePositionalSignatures(record))
                    {
                        if (positionalSignatures.TryGetValue(
                                signature,
                                out string? collidingId))
                        {
                            throw new InvalidOperationException(
                                $"Constructors '{collidingId}' and '{constructorId}' on class '{schemaClass.name}' have the same positional signature and would generate two identical C# constructors. Overloads must differ by arity or parameter type, not only by parameter name.");
                        }
                        positionalSignatures[signature] = constructorId;
                    }
                }
            }

            foreach (var pair in data.constructors)
            {
                ConstructorRecord record = pair.Value
                    ?? throw new InvalidOperationException(
                        $"Constructor '{pair.Key}' is null.");
                if (!string.Equals(pair.Key, record.id, System.StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Constructor dictionary key '{pair.Key}' does not match record id '{record.id}'.");
                }
                if (!TryGetClass(record.classId, out NeoSchemaClass? owningClass))
                {
                    throw new InvalidOperationException(
                        $"Constructor '{record.id}' names missing class '{record.classId}'.");
                }
                if (!claimedByClass.TryGetValue(record.id, out string? claimingClassId)
                    || claimingClassId != record.classId)
                {
                    throw new InvalidOperationException(
                        $"Constructor '{record.id}' is not listed in the constructorIds of its class '{owningClass!.name}'; a disowned constructor is unreachable.");
                }
                ValidateConstructorRecord(record, owningClass!);
            }
        }

        /// <summary>
        /// P49 §1.1/§1.3 — records the class's required constructor as owned.
        /// The record is an ordinary constructor record that is deliberately
        /// absent from <c>constructorIds</c>, so without this claim the
        /// disowned-record guard would reject every project containing a class
        /// with a required constructor. Declaring one alongside member
        /// constructors is rejected here rather than tolerated: a required
        /// constructor is the class's only way in, and an overload beside it
        /// reintroduces the ambiguity the form exists to remove.
        /// </summary>
        private void ClaimRequiredConstructor(
            string classId,
            NeoSchemaClass schemaClass,
            string[] constructorIds,
            Dictionary<string, string> claimedByClass)
        {
            string? requiredConstructorId = schemaClass.requiredConstructorId;
            if (requiredConstructorId is null)
                return;
            if (requiredConstructorId.Length == 0)
            {
                throw new InvalidOperationException(
                    $"Class '{schemaClass.name}' declares an empty required constructor id.");
            }
            if (constructorIds.Length != 0)
            {
                throw new InvalidOperationException(
                    $"Class '{schemaClass.name}' declares a required constructor and {constructorIds.Length} member constructors; a required constructor is the class's only way in.");
            }
            if (!TryGetConstructor(requiredConstructorId, out ConstructorRecord? record))
            {
                throw new InvalidOperationException(
                    $"Class '{schemaClass.name}' names required constructor '{requiredConstructorId}', which is missing from the export. Run `neo pull` and `neo export`.");
            }
            if (record!.classId != classId)
            {
                throw new InvalidOperationException(
                    $"Required constructor '{requiredConstructorId}' is named by class '{schemaClass.name}' but names class '{record.classId}' as its owner.");
            }
            claimedByClass[requiredConstructorId] = classId;
        }

        /// <summary>
        /// <c>record.code</c> is deliberately unchecked: it is authoring
        /// source, and P49 §1.2 made its absence meaningful (a required
        /// constructor that declares no <c>init</c> block stores no code at
        /// all, which is indistinguishable at runtime from a declared but empty
        /// block). The SDK executes <c>record.action</c>, so that — not the
        /// source — is what a truncated export has to be caught by.
        /// </summary>
        private void ValidateConstructorRecord(
            ConstructorRecord record,
            NeoSchemaClass owningClass)
        {
            if (record.action is null)
            {
                throw new InvalidOperationException(
                    $"Constructor '{record.id}' on class '{owningClass.name}' is missing its compiled action. Run `neo pull` and `neo export`.");
            }
            if (record.argumentTypes is null)
            {
                throw new InvalidOperationException(
                    $"Constructor '{record.id}' on class '{owningClass.name}' is missing argumentTypes.");
            }
            var argumentNames = new HashSet<string>(System.StringComparer.Ordinal);
            foreach (FunctionArgumentTypeInfo argument in record.argumentTypes)
            {
                if (string.IsNullOrEmpty(argument.name))
                {
                    throw new InvalidOperationException(
                        $"Constructor '{record.id}' on class '{owningClass.name}' declares an unnamed parameter.");
                }
                if (!argumentNames.Add(argument.name))
                {
                    throw new InvalidOperationException(
                        $"Constructor '{record.id}' on class '{owningClass.name}' declares parameter '{argument.name}' more than once.");
                }
            }

            int expectedParameters = record.argumentTypes.Length + 2;
            if (record.action.parameters is null
                || record.action.parameters.Length != expectedParameters)
            {
                throw new InvalidOperationException(
                    $"Constructor '{record.id}' compiled action has {record.action.parameters?.Length ?? 0} parameters; expected {expectedParameters} (__this__, __root__, and {record.argumentTypes.Length} arguments).");
            }
            if (record.action.parameters[0].id != "__this__"
                || record.action.parameters[1].id != "__root__")
            {
                throw new InvalidOperationException(
                    $"Constructor '{record.id}' compiled action must begin with __this__ and __root__ parameters.");
            }
            for (int i = 0; i < record.argumentTypes.Length; i++)
            {
                string expectedId = $"__arg_{i}__";
                if (record.action.parameters[i + 2].id != expectedId)
                {
                    throw new InvalidOperationException(
                        $"Constructor '{record.id}' compiled argument {i} must use parameter id '{expectedId}'.");
                }
                if (!TypeInfoMatches(
                        record.argumentTypes[i],
                        record.action.parameters[i + 2].typeInfo))
                {
                    throw new InvalidOperationException(
                        $"Constructor '{record.id}' compiled argument {i} type does not match its declared signature.");
                }
            }
            // A constructor body is void — `this` IS the product, so there is
            // nothing to return and the compiled body carries the statement-body
            // Null marker.
            Json.TypeInfo? actionReturnType = record.action.typeInfo;
            if (actionReturnType is null
                || actionReturnType.type != MemberKind.Null
                || !actionReturnType.required)
            {
                throw new InvalidOperationException(
                    $"Constructor '{record.id}' compiled action must declare a required Null return type; a constructor body returns nothing.");
            }

            ConstructorBaseArgument[] baseArguments =
                record.baseArguments ?? System.Array.Empty<ConstructorBaseArgument>();
            // P49 §1.5 — a base clause is a construction expression, so it may
            // carry arguments, an initializer block, or both. Either half alone
            // is a base clause.
            ConstructorBaseInitializerField[] baseInitializerFields =
                record.baseInitializerFields
                ?? System.Array.Empty<ConstructorBaseInitializerField>();
            if (baseArguments.Length == 0
                && record.compiledBaseArguments is not null
                && record.compiledBaseArguments.Length != 0)
            {
                throw new InvalidOperationException(
                    $"Constructor '{record.id}' has compiled base getters but no base clause.");
            }
            if (baseInitializerFields.Length == 0
                && record.compiledBaseInitializerFields is not null
                && record.compiledBaseInitializerFields.Length != 0)
            {
                throw new InvalidOperationException(
                    $"Constructor '{record.id}' has compiled base initializer getters but no base initializer block.");
            }
            if (baseArguments.Length == 0 && baseInitializerFields.Length == 0)
                return;
            if (string.IsNullOrEmpty(owningClass.extendsClassId))
            {
                throw new InvalidOperationException(
                    $"Constructor '{record.id}' has a base clause but class '{owningClass.name}' extends nothing.");
            }
            if (baseArguments.Length != 0)
            {
                if (record.compiledBaseArguments is null
                    || record.compiledBaseArguments.Length != baseArguments.Length)
                {
                    throw new InvalidOperationException(
                        $"Constructor '{record.id}' has {baseArguments.Length} base arguments but {record.compiledBaseArguments?.Length ?? 0} compiled base getters. Run `neo pull` and `neo export`.");
                }
                AssertBaseClauseNamesAreUnique(
                    record.id,
                    System.Array.ConvertAll(baseArguments, argument => argument.name),
                    "base argument");
            }
            if (baseInitializerFields.Length != 0)
            {
                if (record.compiledBaseInitializerFields is null
                    || record.compiledBaseInitializerFields.Length
                        != baseInitializerFields.Length)
                {
                    throw new InvalidOperationException(
                        $"Constructor '{record.id}' has {baseInitializerFields.Length} base initializer fields but {record.compiledBaseInitializerFields?.Length ?? 0} compiled base initializer getters. Run `neo pull` and `neo export`.");
                }
                AssertBaseClauseNamesAreUnique(
                    record.id,
                    System.Array.ConvertAll(baseInitializerFields, field => field.name),
                    "base initializer field");
            }
        }

        /// <summary>
        /// The two halves of a base clause are checked separately because they
        /// name different things — an argument names a base parameter, a field
        /// names a base member — so a name may legitimately appear once in each.
        /// </summary>
        private static void AssertBaseClauseNamesAreUnique(
            string constructorId,
            IReadOnlyList<string> names,
            string subject)
        {
            var seen = new HashSet<string>(System.StringComparer.Ordinal);
            foreach (string name in names)
            {
                if (string.IsNullOrEmpty(name))
                {
                    throw new InvalidOperationException(
                        $"Constructor '{constructorId}' has an unnamed {subject}.");
                }
                if (!seen.Add(name))
                {
                    throw new InvalidOperationException(
                        $"Constructor '{constructorId}' binds {subject} '{name}' more than once.");
                }
            }
        }

        /// <summary>
        /// P43 §6.1.1 — the signatures C# would see. <c>required</c> is
        /// deliberately excluded: <c>T</c> and <c>T?</c> are the same positional
        /// type for a reference type, so two overloads differing only there
        /// would generate two identical C# constructors.
        ///
        /// <para>P65 §2.2 re-judges the rule against every effective arity a
        /// defaulted signature exposes: <c>Foo(int a, int b = 2)</c> occupies
        /// both <c>(int)</c> and <c>(int, int)</c> positionally, so each
        /// prefix from the non-defaulted count up to the full arity is one
        /// signature here, exactly as the web-side declaration-time check
        /// keys them.</para>
        /// </summary>
        private static IReadOnlyList<string> ConstructorCallablePositionalSignatures(
            ConstructorRecord record)
        {
            FunctionArgumentTypeInfo[] argumentTypes =
                record.argumentTypes ?? System.Array.Empty<FunctionArgumentTypeInfo>();
            var parts = new List<string>(argumentTypes.Length);
            foreach (FunctionArgumentTypeInfo argument in argumentTypes)
            {
                parts.Add(ConstructorPositionalTypeKey(argument));
            }
            int minimumArity = NeoParameterDefaults.NonDefaultedCount(argumentTypes);
            var signatures = new List<string>(argumentTypes.Length - minimumArity + 1);
            for (int arity = minimumArity; arity <= argumentTypes.Length; arity++)
            {
                signatures.Add(string.Join(",", parts.GetRange(0, arity)));
            }
            return signatures;
        }

        /// <summary>
        /// One parameter's positional identity, recursing exactly as the
        /// web-side authority <c>neoScriptPositionalTypeKey</c>
        /// (packages/neoscript-language/src/declared-constructors.ts) does.
        ///
        /// <para>Recursion is the whole point: the element type of a
        /// collection, the key enum of an enum-keyed dictionary, and a closed
        /// generic's type arguments all reach the generated C# signature, so
        /// <c>List&lt;int&gt;</c> and <c>List&lt;string&gt;</c> must be two
        /// keys here for the same reason they are two keys on the push side.
        /// Flattening them to the outer <c>MemberKind</c> alone rejects
        /// overload sets the server already accepted, and the rejection lands
        /// at project load rather than at push.</para>
        /// </summary>
        private static string ConstructorPositionalTypeKey(Json.TypeInfo typeInfo)
        {
            string? discriminator = string.Empty;
            string keyDiscriminator = string.Empty;
            Json.TypeInfo? entryTypeInfo = null;
            Dictionary<string, Json.TypeInfo>? typeArguments = null;
            Json.TypeInfo? delegateReturnType = null;
            IReadOnlyList<Json.TypeInfo>? delegateArgumentTypes = null;
            switch (typeInfo)
            {
                // The argument carrier is flat: it holds every discriminator
                // the nested subclasses split across their own fields.
                case FunctionArgumentTypeInfo argument:
                    discriminator = argument.classId
                        ?? argument.interfaceId
                        ?? argument.enumId
                        ?? argument.genericParamId
                        ?? argument.collectionMemberId
                        ?? string.Empty;
                    if (argument.type == MemberKind.Tuple && argument.elements is { } elements)
                        discriminator = string.Join(",", System.Array.ConvertAll(elements, element => ConstructorPositionalTypeKey(element.typeInfo)));
                    if (argument.type == MemberKind.Dictionary)
                        keyDiscriminator = ConstructorPositionalTypeKey(NeoScript.NeoCollectionContract.Key((CollectionTypeInfo)NeoTypeRules.Plain(argument)));
                    entryTypeInfo = argument.entryTypeInfo;
                    typeArguments = argument.typeArguments;
                    delegateReturnType = argument.returnTypeInfo;
                    delegateArgumentTypes = argument.argumentTypes;
                    break;
                case ClassTypeInfo classTypeInfo:
                    discriminator = classTypeInfo.classId;
                    typeArguments = classTypeInfo.typeArguments;
                    break;
                case InterfaceTypeInfo interfaceTypeInfo:
                    discriminator = interfaceTypeInfo.interfaceId;
                    break;
                case EnumTypeInfo enumTypeInfo:
                    discriminator = enumTypeInfo.enumId;
                    break;
                case GenericTypeInfo genericTypeInfo:
                    discriminator = genericTypeInfo.genericParamId;
                    break;
                case CollectionTypeInfo collectionTypeInfo:
                    if (collectionTypeInfo.type == MemberKind.Dictionary)
                        keyDiscriminator = ConstructorPositionalTypeKey(NeoScript.NeoCollectionContract.Key(collectionTypeInfo));
                    entryTypeInfo = collectionTypeInfo.entryTypeInfo;
                    break;
                case LookupTypeInfo lookupTypeInfo:
                    discriminator = lookupTypeInfo.collectionMemberId;
                    entryTypeInfo = lookupTypeInfo.entryTypeInfo;
                    break;
                case TupleTypeInfo tuple:
                    discriminator = string.Join(",", System.Array.ConvertAll(tuple.elements, element => ConstructorPositionalTypeKey(element.typeInfo)));
                    break;
                case ReferenceTypeInfo referenceTypeInfo:
                    entryTypeInfo = referenceTypeInfo.targetTypeInfo;
                    break;
                case DelegateTypeInfo delegateTypeInfo:
                    delegateReturnType = delegateTypeInfo.returnTypeInfo;
                    delegateArgumentTypes = delegateTypeInfo.argumentTypes;
                    break;
                // An action contributes its parameter list and no return
                // type; the leading MemberKind ordinal already separates it
                // from a delegate with the same parameters.
                case ActionTypeInfo actionTypeInfo:
                    delegateArgumentTypes = actionTypeInfo.argumentTypes;
                    break;
            }

            var key = new System.Text.StringBuilder();
            key.Append((int)typeInfo.type)
                .Append('|')
                .Append(discriminator)
                .Append('|')
                .Append(keyDiscriminator);
            if (entryTypeInfo is not null)
            {
                key.Append('<')
                    .Append(ConstructorPositionalTypeKey(entryTypeInfo))
                    .Append('>');
            }
            if (typeArguments is not null && typeArguments.Count != 0)
            {
                // Ordered so two identical closed generics key identically
                // regardless of the JSON's property order.
                var names = new List<string>(typeArguments.Keys);
                names.Sort(System.StringComparer.Ordinal);
                key.Append('{');
                for (int i = 0; i < names.Count; i++)
                {
                    if (i != 0)
                        key.Append(',');
                    key.Append(names[i])
                        .Append('=')
                        .Append(ConstructorPositionalTypeKey(typeArguments[names[i]]));
                }
                key.Append('}');
            }
            if (delegateReturnType is not null || delegateArgumentTypes is not null)
            {
                key.Append("->");
                if (delegateReturnType is not null)
                {
                    key.Append(ConstructorPositionalTypeKey(delegateReturnType));
                }
                key.Append('(');
                if (delegateArgumentTypes is not null)
                {
                    for (int i = 0; i < delegateArgumentTypes.Count; i++)
                    {
                        if (i != 0)
                            key.Append(',');
                        key.Append(ConstructorPositionalTypeKey(
                            delegateArgumentTypes[i]));
                    }
                }
                key.Append(')');
            }
            return key.ToString();
        }

        private void ValidateCallableMembers()
        {
            foreach (var pair in data.members)
            {
                if (pair.Value is DelegateMember delegateMember)
                {
                    ValidateDelegateMember(delegateMember);
                    continue;
                }
                if (pair.Value is ActionMember actionMember)
                {
                    ValidateActionMember(actionMember);
                    continue;
                }
                if (pair.Value is FunctionMember function)
                {
                    ValidateCallableSignature(
                        function,
                        function.returnTypeInfo,
                        function.argumentTypes,
                        function.DeclaredDispatch,
                        "Function",
                        rejectOverrideFields: false);
                    continue;
                }
                if (pair.Value is not NSFunctionMember nsFunction)
                    continue;
                ValidateCallableSignature(
                    nsFunction,
                    nsFunction.returnTypeInfo,
                    nsFunction.argumentTypes,
                    nsFunction.DeclaredDispatch,
                    "NSFunction",
                    rejectOverrideFields: true);
                ValidateNSFunctionMember(nsFunction);
            }
        }

        private static void ValidateDelegateMember(DelegateMember member)
        {
            if (member.returnTypeInfo is null)
            {
                throw new System.InvalidOperationException(
                    $"NSDelegate member '{member.id}' is missing returnTypeInfo.");
            }
            if (member.argumentTypes is null)
            {
                throw new System.InvalidOperationException(
                    $"NSDelegate member '{member.id}' is missing argumentTypes.");
            }
            if (member.argumentTypes.Length > 16)
            {
                throw new System.InvalidOperationException(
                    $"NSDelegate member '{member.id}' exceeds the 16-argument arity cap.");
            }
            FunctionWithReturnType? action = member.defaultValue?.value?.action;
            if (action is null)
                return;
            int expectedParameters = member.argumentTypes.Length + 2;
            if (action.parameters is null
                || action.parameters.Length != expectedParameters)
            {
                throw new System.InvalidOperationException(
                    $"NSDelegate member '{member.id}' closure has {action.parameters?.Length ?? 0} parameters; expected {expectedParameters} (__this__, __root__, and {member.argumentTypes.Length} arguments).");
            }
            if (action.parameters[0].id != "__this__"
                || action.parameters[1].id != "__root__")
            {
                throw new System.InvalidOperationException(
                    $"NSDelegate member '{member.id}' closure must begin with __this__ and __root__ parameters.");
            }
            var parameterIds = new HashSet<string>(expectedParameters, System.StringComparer.Ordinal);
            parameterIds.Add("__this__");
            parameterIds.Add("__root__");
            // Delegate invocation is position-aligned. Revision-12 lambdas
            // deliberately use closure-unique ids so nested frames cannot
            // collide; load validation therefore checks uniqueness and type,
            // not the top-level NSFunction __arg_N__ spelling.
            for (int i = 0; i < member.argumentTypes.Length; i++)
            {
                Variable parameter = action.parameters[i + 2];
                if (string.IsNullOrEmpty(parameter.id))
                {
                    throw new System.InvalidOperationException(
                        $"NSDelegate member '{member.id}' closure parameter {i} has no id.");
                }
                if (!parameterIds.Add(parameter.id))
                {
                    throw new System.InvalidOperationException(
                        $"NSDelegate member '{member.id}' closure parameter {i} repeats id '{parameter.id}'.");
                }
                if (!TypeInfoMatches(
                        member.argumentTypes[i],
                        parameter.typeInfo))
                {
                    throw new System.InvalidOperationException(
                        $"NSDelegate member '{member.id}' closure parameter {i} type does not match its declared signature.");
                }
            }
            if (!TypeInfoMatches(member.returnTypeInfo, action.typeInfo))
            {
                throw new System.InvalidOperationException(
                    $"NSDelegate member '{member.id}' closure return type does not match its declared signature.");
            }
        }

        /// <summary>
        /// P62 §5.3 load validation. Mirrors
        /// <see cref="ValidateDelegateMember"/> minus every closure check —
        /// an action holds member targets only, so there is no closure
        /// envelope to validate — and minus the return slot, because void is
        /// structural. It adds the two rules the listener <i>set</i> brings:
        /// each entry is a member target, and no two entries share a
        /// <c>(memberId, valueId)</c> identity.
        /// </summary>
        private static void ValidateActionMember(ActionMember member)
        {
            if (member.argumentTypes is null)
            {
                throw new System.InvalidOperationException(
                    $"NSAction member '{member.id}' is missing argumentTypes.");
            }
            if (member.argumentTypes.Length > 16)
            {
                throw new System.InvalidOperationException(
                    $"NSAction member '{member.id}' exceeds the 16-argument arity cap.");
            }
            if (member.Requirement == NeoMemberRequirementKind.Required)
            {
                throw new System.InvalidOperationException(
                    $"NSAction member '{member.id}' declares required; an action is never nullable, and its rest state is an empty listener set.");
            }
            NeoActionValue? value = member.defaultValue?.value;
            if (value is null)
                return;
            var identities = new HashSet<string>(System.StringComparer.Ordinal);
            for (int index = 0; index < value.listeners.Count; index++)
            {
                NeoDelegateValue listener = value.listeners[index];
                if (listener is null || !listener.IsMemberTarget)
                {
                    throw new System.InvalidOperationException(
                        $"NSAction member '{member.id}' listener {index} is not a member target; only member references are listeners.");
                }
                if (listener.IsClosure)
                {
                    throw new System.InvalidOperationException(
                        $"NSAction member '{member.id}' listener {index} carries a closure; a listener must be a member reference so it can be deduplicated and removed by identity.");
                }
                if (!identities.Add(NeoActionValue.ListenerIdentity(listener)))
                {
                    throw new System.InvalidOperationException(
                        $"NSAction member '{member.id}' listener {index} duplicates an earlier listener identity; a listener set holds each (memberId, valueId) once.");
                }
            }
        }

        private static void ValidateCallableSignature(
            Member member,
            Json.TypeInfo? returnTypeInfo,
            FunctionArgumentTypeInfo[]? argumentTypes,
            NeoFunctionDispatchKind? dispatch,
            string kind,
            bool rejectOverrideFields)
        {
            bool isOverride = !string.IsNullOrEmpty(member.extendsMemberId);
            if (isOverride)
            {
                if (rejectOverrideFields
                    && (returnTypeInfo is not null
                    || argumentTypes is not null
                    || dispatch.HasValue))
                {
                    throw new System.InvalidOperationException(
                        $"{kind} override '{member.id}' must inherit returnTypeInfo, argumentTypes, and dispatch from its declaration.");
                }
                return;
            }
            if (returnTypeInfo is null)
            {
                throw new System.InvalidOperationException(
                    $"{kind} member '{member.id}' is missing returnTypeInfo.");
            }
            if (argumentTypes is null)
            {
                throw new System.InvalidOperationException(
                    $"{kind} member '{member.id}' is missing argumentTypes.");
            }
        }

        private void ValidateNSFunctionMember(NSFunctionMember member)
        {
            if (member.DeclaredBodyMode.HasValue
                && !System.Enum.IsDefined(
                    typeof(NeoFunctionBodyKind),
                    member.DeclaredBodyMode.Value))
            {
                throw new System.InvalidOperationException(
                    $"NSFunction member '{member.id}' has unsupported bodyMode ordinal '{(int)member.DeclaredBodyMode.Value}'.");
            }
            bool hasLocalCodeField = member.DeclaresWireField("code")
                && member.code is not null;
            bool hasLocalAction = member.DeclaresWireField("action")
                && member.action is not null;
            bool hasLocalBody = string.IsNullOrEmpty(member.extendsMemberId)
                || member.DeclaredBodyMode.HasValue
                || member.DeclaresWireField("uiAction")
                || member.DeclaresWireField("code")
                || member.DeclaresWireField("action");
            if (hasLocalBody
                && member.BodyMode == NeoFunctionBodyKind.UI
                && member.uiAction is null)
            {
                throw new System.InvalidOperationException(
                    $"UI-mode NSFunction member '{member.id}' is missing uiAction.");
            }
            if (hasLocalBody
                && member.BodyMode == NeoFunctionBodyKind.Code
                && member.uiAction is not null)
            {
                throw new System.InvalidOperationException(
                    $"Custom-code NSFunction member '{member.id}' cannot declare uiAction.");
            }
            if (member.Requirement == NeoMemberRequirementKind.Required
                || member.defaultValue is not null
                || !string.IsNullOrEmpty(member.valueId)
                || member.DeclaredStorage.HasValue)
            {
                throw new System.InvalidOperationException(
                    $"NSFunction member '{member.id}' is value-less and cannot declare required/default/value/storage fields.");
            }
            if (hasLocalBody
                && member.BodyMode == NeoFunctionBodyKind.UI
                && !hasLocalAction)
            {
                throw new System.InvalidOperationException(
                    $"UI-mode NSFunction member '{member.id}' is missing its compiled action.");
            }
            if (hasLocalBody
                && member.BodyMode == NeoFunctionBodyKind.Code
                && hasLocalCodeField != hasLocalAction)
            {
                throw new System.InvalidOperationException(
                    $"NSFunction member '{member.id}' must export its local code and compiled action together.");
            }
            if (hasLocalCodeField && string.IsNullOrWhiteSpace(member.code)
                && member.action?.typeInfo?.type != MemberKind.Null)
            {
                throw new System.InvalidOperationException(
                    $"NSFunction member '{member.id}' local code must not be empty.");
            }
            if (member.Modifier == NeoMemberModifierKind.Abstract)
                return;

            if (string.IsNullOrEmpty(member.extendsMemberId)
                && !hasLocalAction)
            {
                throw new System.InvalidOperationException(
                    $"Concrete NSFunction declaration '{member.id}' is missing its compiled action.");
            }

            // The cached fold keeps validating every override in a chain linear.
            NeoChainSignature? signature = NeoScript.NSGetterEvaluator.CallableSignature(this, member.id);
            FunctionWithReturnType? action = member.action;
            if (action is null)
            {
                throw new System.InvalidOperationException(
                    $"Concrete NSFunction member '{member.id}' is missing its compiled action.");
            }
            if (signature?.ReturnTypeInfo is null)
            {
                throw new System.InvalidOperationException(
                    $"Concrete NSFunction member '{member.id}' is missing its inherited signature.");
            }
            FunctionArgumentTypeInfo[] argumentTypes = signature.ArgumentTypes;
            Json.TypeInfo returnTypeInfo = signature.ReturnTypeInfo;
            Dictionary<(string? owner, string? param), (string? owner, string? param)>? genericForwards = null;
            // An override compiles against its own class's bindings, so an
            // inherited generic signature closes through that class first
            // (MinIntWatcher : ValueWatcher<int> compiles Apply(T) as Apply(int)).
            if ((member.returnTypeInfo is null || member.argumentTypes is null)
                && (NeoNSFunctionRuntime.ContainsGeneric(returnTypeInfo)
                    || System.Array.Exists(argumentTypes, NeoNSFunctionRuntime.ContainsGeneric))
                && SchemaOwnerClassId(member.id) is string ownerClassId)
            {
                var chain = ResolveClassInheritanceChain(ownerClassId);
                var environment = NeoGenericResolution.ResolveEnv(chain);
                var parameterOwners = new Dictionary<string, string>();
                foreach (var owner in chain)
                    foreach (var parameter in owner.genericParams ?? (IEnumerable<GenericParamDeclaration>)System.Array.Empty<GenericParamDeclaration>())
                        parameterOwners.Add(parameter.id, owner.id);
                genericForwards = new();
                foreach (var entry in environment)
                    if (!entry.Value.IsBound && parameterOwners.TryGetValue(entry.Key, out var declaringOwner)
                        && parameterOwners.TryGetValue(entry.Value.unboundParamId!, out var forwardedOwner))
                        genericForwards[(declaringOwner, entry.Key)] = (forwardedOwner, entry.Value.unboundParamId);
                NeoGenericResolution.SubstituteCallableSignature(
                    this,
                    argumentTypes,
                    returnTypeInfo,
                    environment,
                    out argumentTypes,
                    out returnTypeInfo);
            }
            int expectedParameters = argumentTypes.Length + 2;
            if (action.parameters is null || action.parameters.Length != expectedParameters)
            {
                throw new System.InvalidOperationException(
                    $"NSFunction member '{member.id}' compiled action has {action.parameters?.Length ?? 0} parameters; expected {expectedParameters} (__this__, __root__, and {argumentTypes.Length} arguments).");
            }
            if (action.parameters[0].id != "__this__"
                || action.parameters[1].id != "__root__")
            {
                throw new System.InvalidOperationException(
                    $"NSFunction member '{member.id}' compiled action must begin with __this__ and __root__ parameters.");
            }
            for (int i = 0; i < argumentTypes.Length; i++)
            {
                string expectedId = $"__arg_{i}__";
                if (action.parameters[i + 2].id != expectedId)
                {
                    throw new System.InvalidOperationException(
                        $"NSFunction member '{member.id}' compiled argument {i} must use parameter id '{expectedId}'.");
                }
                if (!CompiledTypeMatches(
                        argumentTypes[i],
                        action.parameters[i + 2].typeInfo))
                {
                    throw new System.InvalidOperationException(
                        $"NSFunction member '{member.id}' compiled argument {i} type does not match its declared signature.");
                }
            }
            bool validReturn = returnTypeInfo is VoidTypeInfo
                ? action.typeInfo?.type == MemberKind.Null
                    && action.typeInfo.required
                : CompiledTypeMatches(returnTypeInfo, action.typeInfo);
            if (!validReturn)
            {
                throw new System.InvalidOperationException(
                    $"NSFunction member '{member.id}' compiled action return type does not match its declared return type.");
            }
            bool CompiledTypeMatches(Json.TypeInfo declared, Json.TypeInfo? compiled)
            {
                if (TypeInfoMatches(declared, compiled, genericForwards))
                    return true;
                var read = NeoGenericResolution.ReadDialogueSets(declared);
                return !ReferenceEquals(read, declared) && TypeInfoMatches(read, compiled, genericForwards);
            }
        }

        private Dictionary<string, string>? schemaOwnerClassIds;

        /// <summary>The class that first places <paramref name="memberId"/>, matching the server's first-placement rule.</summary>
        internal string? SchemaOwnerClassId(string memberId) =>
            (schemaOwnerClassIds ??= BuildSchemaOwnerClassIds()).TryGetValue(memberId, out string? owner)
                ? owner
                : null;

        private Dictionary<string, string> BuildSchemaOwnerClassIds()
        {
            var owners = new Dictionary<string, string>();
            foreach (NeoSchemaClass schemaClass in data.classes.Values)
            {
                foreach (string memberId in schemaClass.schema.Values)
                    owners.TryAdd(memberId, schemaClass.id);
            }
            return owners;
        }

        private NSFunctionMember? ResolveNSFunctionSignature(string memberId)
        {
            return NeoSchemaClassInheritance.WalkExtendsMemberChain(
                memberId,
                id => data.members.TryGetValue(id, out Member? value) ? value : null,
                current => current switch
                {
                    NSFunctionMember function when function.returnTypeInfo is not null && function.argumentTypes is not null => function,
                    FunctionMember native when native.returnTypeInfo is not null && native.argumentTypes is not null => new NSFunctionMember
                    {
                        id = native.id,
                        name = native.name,
                        returnTypeInfo = native.returnTypeInfo,
                        argumentTypes = native.argumentTypes,
                    },
                    _ => null,
                });
        }

        internal static bool TypeInfoMatches(Json.TypeInfo? left, Json.TypeInfo? right,
            IReadOnlyDictionary<(string? owner, string? param), (string? owner, string? param)>? genericForwards = null)
        {
            if (left is null || right is null)
                return left is null && right is null;
            if (left.type != right.type || left.required != right.required)
                return false;
            if (genericForwards is not null && left.type == MemberKind.Generic
                && NeoTypeRules.Plain(left) is GenericTypeInfo leftGeneric
                && NeoTypeRules.Plain(right) is GenericTypeInfo rightGeneric)
            {
                var leftKey = (leftGeneric.ownerClassId, leftGeneric.genericParamId);
                var rightKey = (rightGeneric.ownerClassId, rightGeneric.genericParamId);
                var leftIdentity = genericForwards.TryGetValue(leftKey, out var leftForward) ? leftForward : leftKey;
                var rightIdentity = genericForwards.TryGetValue(rightKey, out var rightForward) ? rightForward : rightKey;
                return leftGeneric.ownerInterfaceId == rightGeneric.ownerInterfaceId && leftIdentity == rightIdentity;
            }
            if (left.type == MemberKind.Dictionary)
            {
                if (NeoTypeRules.Plain(left) is not CollectionTypeInfo first || NeoTypeRules.Plain(right) is not CollectionTypeInfo second)
                    return false;
                if (first.keyTypeInfo is null && second.keyTypeInfo is null)
                {
                    if (first.keyEnumId != second.keyEnumId)
                        return false;
                }
                else if (!TypeInfoMatches(NeoScript.NeoCollectionContract.Key(first), NeoScript.NeoCollectionContract.Key(second), genericForwards))
                    return false;
            }
            if (left.type == MemberKind.Tuple)
            {
                var a = TupleTypeInfo.From(left)?.elements;
                var b = TupleTypeInfo.From(right)?.elements;
                if (a is null || b is null || a.Length != b.Length)
                    return false;
                for (int i = 0; i < a.Length; i++)
                    if (!TypeInfoMatches(a[i].typeInfo, b[i].typeInfo, genericForwards))
                        return false;
                return true;
            }
            return (left, right) switch
            {
                (FunctionArgumentTypeInfo a, FunctionArgumentTypeInfo b) =>
                    a.classId == b.classId
                    && a.interfaceId == b.interfaceId
                    && a.enumId == b.enumId
                    && a.ownerClassId == b.ownerClassId
                    && a.ownerInterfaceId == b.ownerInterfaceId
                    && a.genericParamId == b.genericParamId
                    && a.collectionMemberId == b.collectionMemberId
                    && a.collectionValueId == b.collectionValueId
                    && TypeInfoMatches(a.entryTypeInfo, b.entryTypeInfo, genericForwards)
                    && TypeArgumentsMatch(a.typeArguments, b.typeArguments, genericForwards)
                    && TypeInfoMatches(a.returnTypeInfo, b.returnTypeInfo, genericForwards)
                    && TypeInfoListsMatch(a.argumentTypes, b.argumentTypes, genericForwards),
                (ClassTypeInfo a, ClassTypeInfo b) =>
                    a.classId == b.classId
                    && TypeArgumentsMatch(a.typeArguments, b.typeArguments, genericForwards),
                (FunctionArgumentTypeInfo a, ClassTypeInfo b) =>
                    a.classId == b.classId
                    && TypeArgumentsMatch(a.typeArguments, b.typeArguments, genericForwards),
                (ClassTypeInfo a, FunctionArgumentTypeInfo b) =>
                    a.classId == b.classId
                    && TypeArgumentsMatch(a.typeArguments, b.typeArguments, genericForwards),
                (InterfaceTypeInfo a, InterfaceTypeInfo b) =>
                    a.interfaceId == b.interfaceId
                    && TypeArgumentsMatch(a.typeArguments, b.typeArguments, genericForwards),
                (FunctionArgumentTypeInfo a, InterfaceTypeInfo b) =>
                    a.interfaceId == b.interfaceId
                    && TypeArgumentsMatch(a.typeArguments, b.typeArguments, genericForwards),
                (InterfaceTypeInfo a, FunctionArgumentTypeInfo b) =>
                    a.interfaceId == b.interfaceId
                    && TypeArgumentsMatch(a.typeArguments, b.typeArguments, genericForwards),
                (EnumTypeInfo a, EnumTypeInfo b) => a.enumId == b.enumId,
                (FunctionArgumentTypeInfo a, EnumTypeInfo b) =>
                    a.enumId == b.enumId,
                (EnumTypeInfo a, FunctionArgumentTypeInfo b) =>
                    a.enumId == b.enumId,
                (GenericTypeInfo a, GenericTypeInfo b) =>
                    a.ownerClassId == b.ownerClassId
                    && a.ownerInterfaceId == b.ownerInterfaceId
                    && a.genericParamId == b.genericParamId,
                (FunctionArgumentTypeInfo a, GenericTypeInfo b) =>
                    a.ownerClassId == b.ownerClassId
                    && a.ownerInterfaceId == b.ownerInterfaceId
                    && a.genericParamId == b.genericParamId,
                (GenericTypeInfo a, FunctionArgumentTypeInfo b) =>
                    a.ownerClassId == b.ownerClassId
                    && a.ownerInterfaceId == b.ownerInterfaceId
                    && a.genericParamId == b.genericParamId,
                (CollectionTypeInfo a, CollectionTypeInfo b) =>
                    TypeInfoMatches(a.entryTypeInfo, b.entryTypeInfo, genericForwards),
                (FunctionArgumentTypeInfo a, CollectionTypeInfo b) =>
                    TypeInfoMatches(a.entryTypeInfo, b.entryTypeInfo, genericForwards),
                (CollectionTypeInfo a, FunctionArgumentTypeInfo b) =>
                    TypeInfoMatches(a.entryTypeInfo, b.entryTypeInfo, genericForwards),
                (LookupTypeInfo a, LookupTypeInfo b) =>
                    a.collectionMemberId == b.collectionMemberId
                    && a.collectionValueId == b.collectionValueId
                    && TypeInfoMatches(a.entryTypeInfo, b.entryTypeInfo, genericForwards),
                (FunctionArgumentTypeInfo a, LookupTypeInfo b) =>
                    a.collectionMemberId == b.collectionMemberId
                    && a.collectionValueId == b.collectionValueId
                    && TypeInfoMatches(a.entryTypeInfo, b.entryTypeInfo, genericForwards),
                (LookupTypeInfo a, FunctionArgumentTypeInfo b) =>
                    a.collectionMemberId == b.collectionMemberId
                    && a.collectionValueId == b.collectionValueId
                    && TypeInfoMatches(a.entryTypeInfo, b.entryTypeInfo, genericForwards),
                (DelegateTypeInfo a, DelegateTypeInfo b) =>
                    TypeInfoMatches(a.returnTypeInfo, b.returnTypeInfo, genericForwards)
                    && TypeInfoListsMatch(a.argumentTypes, b.argumentTypes, genericForwards),
                (FunctionArgumentTypeInfo a, DelegateTypeInfo b)
                    when a.type == MemberKind.NSDelegate =>
                    TypeInfoMatches(a.returnTypeInfo, b.returnTypeInfo, genericForwards)
                    && TypeInfoListsMatch(a.argumentTypes, b.argumentTypes, genericForwards),
                (DelegateTypeInfo a, FunctionArgumentTypeInfo b)
                    when b.type == MemberKind.NSDelegate =>
                    TypeInfoMatches(a.returnTypeInfo, b.returnTypeInfo, genericForwards)
                    && TypeInfoListsMatch(a.argumentTypes, b.argumentTypes, genericForwards),
                // Actions compare on parameters alone — there is no return
                // slot, because void is structural for them (P62 §2).
                (ActionTypeInfo a, ActionTypeInfo b) =>
                    TypeInfoListsMatch(a.argumentTypes, b.argumentTypes, genericForwards),
                (FunctionArgumentTypeInfo a, ActionTypeInfo b)
                    when a.type == MemberKind.NSAction =>
                    TypeInfoListsMatch(a.argumentTypes, b.argumentTypes, genericForwards),
                (ActionTypeInfo a, FunctionArgumentTypeInfo b)
                    when b.type == MemberKind.NSAction =>
                    TypeInfoListsMatch(a.argumentTypes, b.argumentTypes, genericForwards),
                (ReferenceTypeInfo a, ReferenceTypeInfo b) =>
                    TypeInfoMatches(a.targetTypeInfo, b.targetTypeInfo, genericForwards),
                (FunctionArgumentTypeInfo a, ReferenceTypeInfo b) =>
                    TypeInfoMatches(a.targetTypeInfo, b.targetTypeInfo, genericForwards),
                (ReferenceTypeInfo a, FunctionArgumentTypeInfo b) =>
                    TypeInfoMatches(a.targetTypeInfo, b.targetTypeInfo, genericForwards),
                _ => true,
            };
        }

        private static bool TypeInfoListsMatch(
            IReadOnlyList<Json.TypeInfo>? left,
            IReadOnlyList<Json.TypeInfo>? right,
            IReadOnlyDictionary<(string? owner, string? param), (string? owner, string? param)>? genericForwards = null)
        {
            if (left is null || right is null)
                return left is null && right is null;
            if (left.Count != right.Count)
                return false;
            for (int i = 0; i < left.Count; i++)
            {
                if (!TypeInfoMatches(left[i], right[i], genericForwards))
                    return false;
            }
            return true;
        }

        private static bool TypeArgumentsMatch(
            Dictionary<string, Json.TypeInfo>? left,
            Dictionary<string, Json.TypeInfo>? right,
            IReadOnlyDictionary<(string? owner, string? param), (string? owner, string? param)>? genericForwards = null)
        {
            if (left is null || right is null)
                return left is null && right is null;
            if (left.Count != right.Count)
                return false;
            foreach (var pair in left)
            {
                if (!right.TryGetValue(pair.Key, out Json.TypeInfo? other)
                    || !TypeInfoMatches(pair.Value, other, genericForwards))
                {
                    return false;
                }
            }
            return true;
        }

        internal bool TryGetEnum<TEnum>(string id, [NotNullWhen(true)] out TEnum? enumInfo) where TEnum : Enum
        {
            if (data.enums.TryGetValue(id, out var idMatch))
            {
                if (idMatch is TEnum match)
                {
                    enumInfo = match;
                    return true;
                }
            }
            enumInfo = null;
            return false;
        }

        protected ProjectSaveData BuildDefaultSaveData()
        {
            ProjectSaveData empty = new()
            {
                // A user file's name is fixed (§5.1).
                name = IsUserClient ? "User" : BuildNewSaveName(),
                projectId = data.project.id,
                version = BuildSaveVersionData(),
                createdAt = NeoTimestamp.Now(),
                // leave `values` empty until value(s) are written at runtime (sparse overlay)
                values = new(),
            };
            return empty;
        }

        protected ProjectSaveData BuildDefaultSessionData()
        {
            return new()
            {
                name = "",
                projectId = data.project.id,
                version = BuildSaveVersionData(),
                createdAt = NeoTimestamp.Now(),
                values = new(),
            };
        }

        protected string BuildNewSaveName()
        {
            string? configuredName = SaveOptions.BuildSaveName?.Invoke();
            return string.IsNullOrWhiteSpace(configuredName) ? BuildDefaultSaveName() : configuredName!;
        }

        private static string BuildDefaultSaveName()
        {
            lock (saveNameRandomLock)
            {
                string adjective = saveNameAdjectives[saveNameRandom.Next(saveNameAdjectives.Length)];
                string noun = saveNameNouns[saveNameRandom.Next(saveNameNouns.Length)];
                int suffix = saveNameRandom.Next(100, 1000);
                return $"{adjective}-{noun}-{suffix}";
            }
        }

        protected VersionData BuildSaveVersionData()
        {
            string id = data.metadata?.versionId ?? "";
            string label = data.metadata?.semver?.label ?? "";
            if (string.IsNullOrWhiteSpace(label))
                label = id;
            return new VersionData
            {
                id = id,
                label = label,
            };
        }

        // Sparse overlay: Save/Session stores start empty. The root and
        // every authored default resolve by their stable id through
        // <see cref="TryGetOverlaidValue"/> (save/session value ?? authored),
        // so there is nothing to seed up-front — a value only enters a
        // writable store when it is first written (clone-on-write at its
        // stable id). Eager full-graph cloning is intentionally gone.
        private void InitializeSessionDefaults()
        {
        }

        private void InitializeSaveDefaults()
        {
        }

        private void ValidateRootClassMember(string memberId, string projectFieldName)
        {
            if (string.IsNullOrEmpty(memberId))
            {
                throw new System.InvalidOperationException(
                    $"Project field '{projectFieldName}' is required.");
            }
            if (!data.members.TryGetValue(memberId, out Member? member))
            {
                throw new System.InvalidOperationException(
                    $"Project field '{projectFieldName}' references missing member '{memberId}'.");
            }
            if (member is not ClassMember)
            {
                throw new System.InvalidOperationException(
                    $"Project field '{projectFieldName}' must reference a Class member, but '{memberId}' is {NeoDiagnostic.NameOf(member)}.");
            }
        }

        protected ProjectSaveData? DeserializeSaveData(string json) => ParseSave(json);

        private static ProjectSaveData? ParseSave(string json)
        {
            var save = NeoInterningJsonReader.DeserializeSave<ProjectSaveData>(json);
            NeoSaveFormat.RequireSupported(save?.requiredSaveFormatRevision);
            return save;
        }

        private List<ObjectMemberValue>? departingPlacements;

        private void ReleasePlacement(ObjectMemberValue row)
        {
            // A hook can have materialized the row or placed it again.
            if (row.inlineFields is { } fields && row.StoredCount == 0
                && !ReferenceEquals(saveData.values.GetValueOrDefault(row.id), row))
            {
                row.inlineFields = null;
                fields.Return();
            }
        }

        internal readonly Dictionary<string, ObjectMemberValue> pendingFields = new();
        internal void MaterializePrivate(ObjectMemberValue obj, string? key = null)
        {
            if (obj.inlineFields is not { } pending)
                return;
            bool departed = !saveData.values.TryGetValue(obj.id, out var current) || !ReferenceEquals(current, obj);
            if (departed && (!IsDeparted(obj.id) || !ReferenceEquals(ReadDepartedNode(obj.id).save, obj)))
                return;
            int before = obj.StoredCount;
            if (pending.Expand(this, obj, key, departed: departed))
            {
                _ = obj.Materialized;
                obj.inlineFields = null;
                if (departed)
                    return;
                pendingFields.Remove(obj.id);
                IndexLookupBindingRow(NeoValueOwnership.Save, obj.id, obj);
            }
            if (!departed && obj.StoredCount != before)
                IndexPlacementParent(NeoValueOwnership.Save, obj);
        }
        internal void InstallPrivate(NeoValueOwnership owner, MemberValue row, bool departed = false)
        {
            if (departed)
            {
                // A hook can request a literal even after the owner left Save.
                // Never install such a child into a live store or a grid index.
                departedNodes.Add(row.id, owner == NeoValueOwnership.Save
                    ? (null, row, RowLayer.Save, null, default)
                    : (null, null, default, row, owner));
                return;
            }
            if (owner == NeoValueOwnership.Save && row.containerId == null && row.comparer == null
                && !hasListenerSources && row.copiedChangeListeners == null
                && ExistingValueNode(row.id) == null && !writableValueSubscriptions.ContainsKey(row.id)
                && (row is not ObjectMemberValue obj || obj.inlineFields != null && obj.StoredCount == 0)
                && row is not ArrayMemberValue { value: { Length: > 0 } })
            {
                saveData.values.Add(row.id, row);
                TrackFootprintPin(row.id);
                NoteEffectRowChange(owner, row.id, row);
                if (!suppressLiveAutoCommit && loader is NeoSaveSynchronizer live)
                    live.MarkDirtyValue(row.id, null);
                NodeRevision++;
                return;
            }
            StoreWritableValue(owner, row);
            if (!suppressLiveAutoCommit && owner == NeoValueOwnership.Save && loader is NeoSaveSynchronizer sync)
                sync.MarkDirtyValue(row.id, null);
        }

        public string SerializeSaveData() => SaveSnapshot().ToString(Formatting.None);

        // Applying a pending set can detach another entry, and a retirement
        // callback can in turn edit a set. Settle both before taking dirty ids.
        private void FlushSaveRemovals()
        {
            do
            {
                SetRemovals?.Flush();
                FlushRetiredEntries();
            }
            while (SetRemovals is not null);
            MaterializePlacedFields();
        }

        private void MaterializePlacedFields()
        {
            while (pendingFields.Count != 0)
            {
                foreach (var obj in new List<ObjectMemberValue>(pendingFields.Values))
                {
                    MaterializePrivate(obj);
                    pendingFields.Remove(obj.id);
                }
            }
        }

        private JObject SaveSnapshot() => CaptureSave().Serialize();

        /// <summary>
        /// Captures the save for serialization off the main thread. Session
        /// ownership is slot-owned, so it resolves once per class here rather
        /// than once per row field on the worker.
        /// </summary>
        internal SaveCapture CaptureSave(bool captureListenerEndpoints = false,
            IReadOnlyDictionary<string, HashSet<string>>? listenerOwners = null,
            NeoSaveSynchronizer.DirtyRecords? dirty = null)
        {
            FlushSaveRemovals();
            var sessionKeysByClass = new Dictionary<string, string[]>();
            foreach (var value in PersistedData.values.Values)
                if (value is ObjectMemberValue { classId: { Length: > 0 } classId, value: { Count: > 0 } }
                    && !sessionKeysByClass.ContainsKey(classId))
                    sessionKeysByClass[classId] = SessionFieldKeys(classId);
            // Runtime retention includes inputs of temporary Session recipes.
            // A saved graph must stand on its own after those recipes disappear.
            var snapshot = PersistedData.DetachedCopy();
            // An empty dirty set requests a full diff; adding marks would narrow it.
            var targetedDirty = dirty is { IsEmpty: false } ? dirty : null;
            var reachable = HasUnplacedPersistedRecipe()
                ? BuildReachableWritableValueIds(PersistedOwnership, includeOtherStoreInputs: false)
                : null;
            var omitted = new HashSet<string>();
            if (reachable is not null)
                foreach (var id in snapshot.values.Keys)
                    if (!reachable.Contains(id))
                        omitted.Add(id);
            foreach (string id in omitted)
            {
                snapshot.values.Remove(id);
                targetedDirty?.MarkValue(id, null);
            }
            if (snapshot.changeListeners is not null && omitted.Count != 0)
            {
                // Include every surviving endpoint if filtering changes a map,
                // even when its owner was not among the caller's dirty records.
                listenerOwners = null;
                foreach (var root in NeoCollections.Snapshot(snapshot.changeListeners))
                {
                    var map = new NeoChangeListenerMap();
                    foreach (var owner in root.Value)
                    {
                        if (!DurableEndpoint(owner.Key))
                        {
                            targetedDirty?.MarkListener(root.Key, owner.Key);
                            continue;
                        }
                        var slots = new Dictionary<string, NeoDelegateValue[]>();
                        foreach (var slot in owner.Value)
                        {
                            var targets = System.Array.FindAll(slot.Value, target => target.valueId is null || DurableEndpoint(target.valueId));
                            slots[slot.Key] = targets;
                            if (targets.Length != slot.Value.Length)
                                targetedDirty?.MarkListener(root.Key, owner.Key);
                        }
                        map[owner.Key] = slots;
                    }
                    snapshot.changeListeners[root.Key] = map;
                }
            }
            var endpoints = captureListenerEndpoints ? CaptureListenerEndpoints(listenerOwners) : null;
            if (endpoints is not null && reachable is not null)
                foreach (string id in NeoCollections.Snapshot(endpoints.Keys))
                    if (!DurableEndpoint(id))
                        endpoints.Remove(id);
            return new SaveCapture(this, snapshot, sessionKeysByClass, endpoints);

            bool DurableEndpoint(string id) => reachable is null
                || ListenerOwnerScope(PersistedOwnership, id) != PersistedOwnership
                || reachable.Contains(id);
        }

        private string[] SessionFieldKeys(string classId)
        {
            List<string>? keys = null;
            var resolved = new HashSet<string>();
            foreach (var entry in ResolveInstanceSurfaceSchema(classId))
            {
                if (resolved.Contains(entry.schemaKey)
                    || !TryGetMember(entry.memberId, out Member? member))
                    continue;
                resolved.Add(entry.schemaKey);
                if (ChildOwnership(member, PersistedOwnership) == NeoValueOwnership.Session)
                    (keys ??= new List<string>()).Add(entry.schemaKey);
            }
            return keys?.ToArray() ?? System.Array.Empty<string>();
        }

        internal sealed class SaveCapture
        {
            private readonly NeoClient client;
            private readonly ProjectSaveData save;
            private readonly Dictionary<string, string[]> sessionKeysByClass;

            public SaveCapture(
                NeoClient client,
                ProjectSaveData save,
                Dictionary<string, string[]> sessionKeysByClass,
                IReadOnlyDictionary<string, GameSaveListenerEndpointLocator>? listenerEndpoints)
            {
                ListenerEndpoints = listenerEndpoints;
                this.save = save;
                this.sessionKeysByClass = sessionKeysByClass;
                this.client = client;
                System.Threading.Interlocked.Increment(ref client.openSaveCaptures);
            }

            public IReadOnlyDictionary<string, MemberValue> Values => save.values;
            public IReadOnlyDictionary<string, GameSaveListenerEndpointLocator>? ListenerEndpoints
            {
                get;
            }

            /// <summary>
            /// The save JSON without session-owned field links. Thread-safe.
            /// Closes the capture, so call it once.
            /// </summary>
            public JObject Serialize()
            {
                try
                {
                    return SerializeRows();
                }
                finally
                {
                    System.Threading.Interlocked.Decrement(ref client.openSaveCaptures);
                }
            }

            private JObject SerializeRows()
            {
                var snapshot = JObject.FromObject(save);
                if (snapshot["values"] is not JObject values)
                    return snapshot;
                foreach (var pair in save.values)
                {
                    if (pair.Value is ObjectMemberValue { classId: { } classId }
                        && sessionKeysByClass.TryGetValue(classId, out var keys)
                        && keys.Length > 0
                        && values[pair.Key]?["value"] is JObject fields)
                        foreach (var key in keys)
                            fields.Remove(key);
                }
                return snapshot;
            }
        }

        private void CaptureCommittedSaveState()
        {
            (committedSaveState, committedSaveSemanticState) = BuildSaveBaseline(CaptureSave());
        }

        private static (JObject, JToken) BuildSaveBaseline(SaveCapture capture)
        {
            var state = capture.Serialize();
            return (state, NeoSemanticJson.SaveEnvelope(state));
        }

        /// <summary>
        /// Copies the header fields a commit stamps after its no-op check into
        /// the snapshot that check already built, so the save serializes once.
        /// </summary>
        private void StampSaveHeader(JObject snapshot, JObject semantic)
        {
            snapshot["updatedAt"] = JToken.FromObject(PersistedData.updatedAt);
            StampSaveHeaderField(snapshot, semantic, "platforms", PersistedData.platforms);
            StampSaveHeaderField(snapshot, semantic, "systems", PersistedData.systems);
            StampSaveHeaderField(snapshot, semantic, "inputDevices", PersistedData.inputDevices);
        }

        private static void StampSaveHeaderField(
            JObject snapshot,
            JObject semantic,
            string name,
            object? value)
        {
            var token = value is null ? JValue.CreateNull() : JToken.FromObject(value);
            snapshot[name] = token;
            semantic[name] = NeoSemanticJson.Canonicalize(token);
        }

        /// <summary>
        /// Same-value setters may have stamped their in-memory row before the
        /// commit boundary proved the batch semantic no-op. Finds the captured
        /// rows whose committed timestamps differ, so a suppressed commit can
        /// put them back and stay timestamp-neutral to the running game.
        /// Thread-safe.
        /// </summary>
        private static List<(MemberValue row, NeoTimestamp createdAt, NeoTimestamp updatedAt)>
            CommittedRowTimestamps(SaveCapture capture, JObject snapshot, JObject baseline)
        {
            var restores = new List<(MemberValue, NeoTimestamp, NeoTimestamp)>();
            if (baseline["values"] is not JObject baselineValues
                || snapshot["values"] is not JObject values)
                return restores;
            foreach (var pair in capture.Values)
            {
                if (!baselineValues.TryGetValue(pair.Key, out var baselineRow)
                    || !NeoSemanticJson.ProjectRecordsEqual(values[pair.Key], baselineRow))
                    continue;
                var createdAt = ReadTimestamp(baselineRow["createdAt"], pair.Value.createdAt);
                var updatedAt = ReadTimestamp(baselineRow["updatedAt"], pair.Value.updatedAt);
                if (!createdAt.Equals(pair.Value.createdAt) || !updatedAt.Equals(pair.Value.updatedAt))
                    restores.Add((pair.Value, createdAt, updatedAt));
            }
            return restores;
        }

        /// <param name="restoreHeader">False when a write landed after the
        /// capture: the header then belongs to that write's commit.</param>
        private void RestoreCommittedSaveMetadata(
            JObject baseline,
            List<(MemberValue row, NeoTimestamp createdAt, NeoTimestamp updatedAt)> rows,
            bool restoreHeader)
        {
            if (restoreHeader)
            {
                PersistedData.projectId = baseline["projectId"]?.Value<string>()
                    ?? PersistedData.projectId;
                PersistedData.createdAt = ReadTimestamp(baseline["createdAt"], PersistedData.createdAt);
                PersistedData.updatedAt = ReadTimestamp(baseline["updatedAt"], PersistedData.updatedAt);
            }
            foreach (var (row, createdAt, updatedAt) in rows)
            {
                row.createdAt = createdAt;
                row.updatedAt = updatedAt;
            }
        }

        private static NeoTimestamp ReadTimestamp(
            JToken? value,
            NeoTimestamp fallback)
        {
            return value?.Type is JTokenType.Integer or JTokenType.Float
                ? new NeoTimestamp(value.Value<double>())
                : fallback;
        }

        /// <summary>
        /// Applies an externally-merged save content blob into the running
        /// value graph <b>in place</b> — the inbound side of live save sessions
        /// (<c>specs/live-save-sessions.md</c>): a co-editor (e.g. the web
        /// tool) patched the session's live snapshot and the synchronizer
        /// delivered the merged content via
        /// <see cref="INeoLiveContentSource.OnLiveContentChanged"/> (the client
        /// subscribes itself on construction). Each changed overlay row is
        /// re-shadowed at its stable id, raising the same typed change events
        /// a local write raises (so generated subscriptions like
        /// <c>Save.OnChanged(...)</c> fire, with
        /// <see cref="NeoChangeSource.External"/>), and rows the incoming
        /// content no longer carries fall back to the authored defaults.
        /// </summary>
        internal void ApplyExternalSaveContent(string content)
        {
            if (string.IsNullOrWhiteSpace(content))
            {
                throw new System.ArgumentException(
                    "External save content cannot be empty.", nameof(content));
            }

            if (!LocalGameSaveLoader.TryLoad(content, out var incoming))
            {
                throw new System.InvalidOperationException(
                    "External save content could not be parsed as a save file.");
            }

            if (!incoming.TryDeserializeValues(out var rows))
            {
                Debug.LogWarning(
                    "[NeoCompose] External save content's values cannot be read against the " +
                    "current schema; skipping the live apply (the cloud copy is untouched).");
                return;
            }
            // The same P127 §15 rules as a load, before anything changes.
            Dictionary<string, PendingSaveRow> pending = CheckExternalSaveRows(incoming, rows);

            // An inbound apply is already server state: re-shadowing it must
            // raise the typed change events but never loop back into the live
            // auto-commit (the synchronizer's baseline already covers it).
            suppressLiveAutoCommit = true;
            CurrentChangeSource = NeoChangeSource.External;
            try
            {
                var plan = new NeoWritePlan(this, incoming.requiredSaveFormatRevision ?? NeoSaveFormat.LegacyRevision);
                var changedValueIds = new HashSet<string>(System.StringComparer.Ordinal);
                MaterializePlacedFields();
                foreach (string id in persistedValues.Keys)
                {
                    if (rows.ContainsKey(id))
                        continue;
                    plan.Remove(PersistedOwnership, id);
                    changedValueIds.Add(id);
                }
                foreach (MemberValue row in rows.Values)
                {
                    if (persistedValues.TryGetValue(row.id, out var existing)
                        && JsonConvert.SerializeObject(existing) == JsonConvert.SerializeObject(row))
                        continue;
                    plan.Set(PersistedOwnership, row);
                    changedValueIds.Add(row.id);
                }
                // Bindings diff by member id.
                var memberIds = new HashSet<string>(PersistedData.staticBindings.Keys);
                memberIds.UnionWith(incoming.staticBindings.Keys);
                foreach (string memberId in memberIds)
                {
                    bool hadBefore = PersistedData.staticBindings.TryGetValue(memberId, out string? before);
                    bool hasAfter = incoming.staticBindings.TryGetValue(memberId, out string? after);
                    if (hadBefore == hasAfter && (!hadBefore || before == after))
                        continue;
                    plan.Bind(PersistedOwnership, memberId, hasAfter, after);
                }
                var listenerRoots = new HashSet<string>(PersistedData.changeListeners?.Keys ?? (IEnumerable<string>)System.Array.Empty<string>());
                if (incoming.changeListeners is not null)
                    listenerRoots.UnionWith(incoming.changeListeners.Keys);
                foreach (string rootId in listenerRoots)
                {
                    var before = PersistedData.changeListeners?.GetValueOrDefault(rootId);
                    var after = incoming.changeListeners?.GetValueOrDefault(rootId);
                    if (NeoChangeListenerMap.Same(before, after))
                        continue;
                    var owners = new HashSet<string>(before?.Keys ?? (IEnumerable<string>)System.Array.Empty<string>());
                    if (after is not null)
                        owners.UnionWith(after.Keys);
                    foreach (string ownerId in owners)
                        plan.SetListenerEntry(PersistedOwnership, rootId, ownerId, after?.GetValueOrDefault(ownerId));
                }
                plan.ReplacesStaticConstructions = true;
                plan.StaticConstructionSnapshot = incoming.staticConstructions;
                plan.Commit();
                AdoptPendingSaveRows(pending);
            }
            finally
            {
                suppressLiveAutoCommit = false;
                CurrentChangeSource = NeoChangeSource.Local;
            }
        }

        private void HandleLiveContentChanged(string content)
        {
            if (isDisposed)
                return;
            ApplyExternalSaveContent(content);
        }

        /// <summary>
        /// Persist the current save. Set <paramref name="forceCapture"/> when
        /// importing JSON through this client to submit a fresh capture even
        /// when it matches the client's loaded baseline. This regenerates
        /// transient listener paths; it does not force a server mutation or
        /// bypass conflict checks.
        /// </summary>
        public Awaitable CommitAsync(bool replaceSnapshot = false, bool forceCapture = false) =>
            CommitCoreAsync(replaceSnapshot, flushLiveImmediately: true, forceCapture);

        private readonly Queue<AwaitableCompletionSource> queuedCommits = new();
        private bool commitRunning;

        /// <summary>
        /// True while save writes have not settled: a commit is running or
        /// queued, or a live session's auto-commit is scheduled. Drives a saving
        /// indicator; a save on quit or pause keeps running until it is false.
        /// </summary>
        public bool IsCommitting => commitRunning || liveAutoCommitScheduled;

        /// <summary>
        /// Commits run one at a time, in call order: each serializes on a
        /// worker, and the persisted file must land in commit order.
        /// </summary>
        private async Awaitable CommitCoreAsync(bool replaceSnapshot, bool flushLiveImmediately, bool forceCapture = false)
        {
            await AcquireCommitTurnAsync();
            var synchronizer = loader as NeoSaveSynchronizer;
            NeoSaveSynchronizer.DirtyRecords? dirty = null;
            try
            {
                // A co-editor revision being applied lands first, so the
                // capture includes it and this stage persists after it.
                if (synchronizer != null)
                    await synchronizer.WaitForRevisionApplyAsync();
                // C#'s writes to held cultures mark their rows before the
                // capture takes the marks (P127 §12.1).
                FlushRetiredEntries();
                PublishHeldPayloadWrites(PersistedOwnership);
                FlushSaveRemovals();
                if (synchronizer != null)
                    dirty = synchronizer.TakeDirtyRecords();
                var listenerOwners = forceCapture || PersistedData.serverId is null ? null : synchronizer?.ListenerOwnersForCapture(dirty);
                await CommitSaveAsync(CaptureSave(captureListenerEndpoints: true, listenerOwners, dirty), dirty, replaceSnapshot, flushLiveImmediately, forceCapture);
            }
            catch
            {
                // The next commit must carry these writes to the cloud.
                await Awaitable.MainThreadAsync();
                if (dirty != null)
                    synchronizer!.RestoreDirtyRecords(dirty);
                throw;
            }
            finally
            {
                await ReleaseCommitTurnAsync();
            }
        }

        private async Awaitable AcquireCommitTurnAsync()
        {
            if (commitRunning)
            {
                var turn = new AwaitableCompletionSource();
                queuedCommits.Enqueue(turn);
                await turn.Awaitable;
            }
            commitRunning = true;
            PublishLocalWritesPending();
        }

        private async Awaitable ReleaseCommitTurnAsync()
        {
            // A custom loader can complete on a worker; hand the queue on
            // from the main thread.
            await Awaitable.MainThreadAsync();
            if (queuedCommits.Count > 0)
            {
                queuedCommits.Dequeue().SetResult();
            }
            else
            {
                commitRunning = false;
                PublishLocalWritesPending();
            }
        }

        /// <summary>Runs <paramref name="work"/> in the commit queue, so no commit interleaves with it.</summary>
        internal async Awaitable RunCommitTurnAsync(System.Func<Awaitable> work)
        {
            await AcquireCommitTurnAsync();
            try
            {
                await work();
            }
            finally
            {
                await ReleaseCommitTurnAsync();
            }
        }

        /// <summary>
        /// Replaces the persisted layer with another file's content in place
        /// (P104 §4.4): change events fire for the values that differ, pending
        /// writes are dropped, and the next commit diffs against
        /// <paramref name="content"/>. The caller holds the commit turn.
        /// </summary>
        internal void ReplacePersistedContent(string content)
        {
            ApplyExternalSaveContent(content);
            AdoptPersistedIdentity(LocalGameSaveLoader.Load(content));
            (loader as NeoSaveSynchronizer)?.TakeDirtyRecords();
            CaptureCommittedSaveState();
        }

        /// <summary>Takes <paramref name="file"/>'s synchronization identity, keeping the values.</summary>
        internal void AdoptPersistedIdentity(LocalGameSave file)
        {
            PersistedData.customId = file.customId;
            PersistedData.releaseChannelId = file.releaseChannelId;
            PersistedData.serverId = file.serverId;
            PersistedData.snapshotId = file.snapshotId;
            PersistedData.snapshotRevision = file.snapshotRevision;
            PersistedData.synchronizedAt = file.synchronizedAt;
            PersistedData.name = file.name;
        }

        /// <summary>
        /// The main thread only captures the save and stamps its header;
        /// serializing, the no-op check and the content string run on a
        /// worker.
        /// </summary>
        private async Awaitable CommitSaveAsync(
            SaveCapture capture,
            NeoSaveSynchronizer.DirtyRecords? dirty,
            bool replaceSnapshot,
            bool flushLiveImmediately,
            bool forceCapture)
        {
            long capturedRevision = WriteRevision;
            var baseline = committedSaveState;
            var baselineSemantic = committedSaveSemanticState;
            JObject snapshot;
            JObject semantic;
            List<(MemberValue row, NeoTimestamp createdAt, NeoTimestamp updatedAt)>? restores = null;
            await Awaitable.BackgroundThreadAsync();
            try
            {
                snapshot = capture.Serialize();
                semantic = (JObject)NeoSemanticJson.SaveEnvelope(snapshot);
                if (!forceCapture && baseline is not null
                    && baselineSemantic is not null
                    && JToken.DeepEquals(baselineSemantic, semantic))
                    restores = CommittedRowTimestamps(capture, snapshot, baseline);
            }
            finally
            {
                await Awaitable.MainThreadAsync();
            }
            if (restores is not null)
            {
                RestoreCommittedSaveMetadata(
                    baseline!, restores, restoreHeader: WriteRevision == capturedRevision);
                if (dirty != null)
                    ((NeoSaveSynchronizer)loader).RestoreDirtyRecords(dirty);
                return;
            }

            var savedAt = NeoTimestamp.Now();
            PersistedData.updatedAt = savedAt;
            CaptureSaveDiagnostics(savedAt);
            StampSaveHeader(snapshot, semantic);
            string content;
            LocalGameSave local;
            await Awaitable.BackgroundThreadAsync();
            try
            {
                content = snapshot.ToString(Formatting.None);
                local = LocalGameSaveLoader.FromSnapshot(snapshot);
                local.listenerEndpoints = capture.ListenerEndpoints;
            }
            finally
            {
                await Awaitable.MainThreadAsync();
            }
            if (loader is NeoSaveSynchronizer synchronizer)
            {
                await synchronizer.CommitSaveContentAsync(
                    content,
                    local,
                    replaceSnapshot,
                    flushLiveImmediately,
                    dirty,
                    skipUnchangedSnapshot: forceCapture);
                await Awaitable.MainThreadAsync();
                // The next capture starts from this acknowledged snapshot, even
                // when gameplay queued another edit while this commit awaited I/O.
                // Only synchronization identity changes here; never replace values.
                if (synchronizer.ActiveSave is { } acknowledged)
                {
                    PersistedData.customId = acknowledged.customId;
                    PersistedData.releaseChannelId = acknowledged.releaseChannelId;
                    PersistedData.serverId = acknowledged.serverId;
                    PersistedData.snapshotId = acknowledged.snapshotId;
                    PersistedData.snapshotRevision = acknowledged.snapshotRevision;
                    PersistedData.synchronizedAt = acknowledged.synchronizedAt;
                    StampSaveHeaderField(snapshot, semantic, "customId", PersistedData.customId);
                    StampSaveHeaderField(snapshot, semantic, "releaseChannelId", PersistedData.releaseChannelId);
                    StampSaveHeaderField(snapshot, semantic, "serverId", PersistedData.serverId);
                    StampSaveHeaderField(snapshot, semantic, "snapshotId", PersistedData.snapshotId);
                    StampSaveHeaderField(snapshot, semantic, "snapshotRevision", PersistedData.snapshotRevision);
                    StampSaveHeaderField(snapshot, semantic, "synchronizedAt", PersistedData.synchronizedAt);
                }
            }
            else
            {
                await loader.CommitSaveContentAsync(content, replaceSnapshot);
                await Awaitable.MainThreadAsync();
            }
            committedSaveState = snapshot;
            committedSaveSemanticState = semantic;
        }

        public int RunGarbageCollector()
        {
            var reachable = BuildReachableSaveValueIds();
            var unlinkedValueIds = new List<string>();
            foreach (var valueId in PersistedData.values.Keys)
                if (!reachable.Contains(valueId))
                    unlinkedValueIds.Add(valueId);
            // An unlinked row can own a row that is still reachable, such as
            // a recipe's constructor argument, so only unlinked rows go.
            var removed = new HashSet<string>();
            foreach (var valueId in unlinkedValueIds)
            {
                RemoveWritableValueAndDescendantsIfUnlinked(NeoValueOwnership.Save, valueId, reachable, removed);
            }
            return unlinkedValueIds.Count;
        }

        public IReadOnlyList<string> FindUnlinkedSaveValueIds()
        {
            var reachable = BuildReachableSaveValueIds();

            var unlinked = new List<string>();
            foreach (var valueId in PersistedData.values.Keys)
            {
                if (!reachable.Contains(valueId))
                    unlinked.Add(valueId);
            }
            return unlinked;
        }

        /// <summary>The project root member of a store.</summary>
        private string RootMemberId(NeoValueOwnership ownership) => ownership switch
        {
            NeoValueOwnership.Asset => data.project.rootAssetsMemberId,
            NeoValueOwnership.Save => data.project.rootSaveFileMemberId,
            NeoValueOwnership.Session => data.project.rootSessionMemberId,
            NeoValueOwnership.User => data.project.rootUserMemberId,
            _ => throw new System.InvalidOperationException($"Unknown value ownership '{ownership}'."),
        };

        private HashSet<string> BuildReachableSaveValueIds()
        {
            return BuildReachableWritableValueIds(PersistedOwnership);
        }

        // A local deletion usually releases a small owned graph. Walk its
        // indexed incoming edges first. This proof deliberately admits extra
        // edges: any possible root falls back to the full collector, so it can
        // never delete a row just because an edge could not be typed precisely.
        // The unreachability walk's membership memo, kept between walks.
        private CollectionMembership? idleMembership;

        /// <param name="live">A row the caller knows is held, so nothing it links is unreachable.</param>
        internal bool CanProveUnreachable(NeoValueOwnership ownership, IReadOnlyList<string> valueIds, string? live = null)
        {
            HashSet<string> staticRoots = RentIdSet();
            HashSet<string> visited = RentIdSet();
            HashSet<string> parents = RentIdSet();
            Queue<string> pending = RentIdQueue();
            CollectionMembership membership = idleMembership ?? new CollectionMembership();
            idleMembership = null;
            try
            {
                return CanProveUnreachable(ownership, valueIds, live, staticRoots, visited, parents, pending, membership);
            }
            finally
            {
                ReturnIdSet(staticRoots);
                ReturnIdSet(visited);
                ReturnIdSet(parents);
                ReturnIdQueue(pending);
                membership.Clear();
                idleMembership = membership;
            }
        }

        private bool CanProveUnreachable(
            NeoValueOwnership ownership,
            IReadOnlyList<string> valueIds,
            string? live,
            HashSet<string> staticRoots,
            HashSet<string> visited,
            HashSet<string> parents,
            Queue<string> pending,
            CollectionMembership membership)
        {
            // Default targets are immutable until the next schema/partition
            // change. Only a static overlay can redirect or unset one.
            var defaults = GetWritableStore(ownership).staticBindings.Count == 0 && !(candidateReadPlan?.Bindings.Count > 0)
                ? ValueInferenceIndex.StaticDefaults(this, ownership) : null;
            if (defaults is null)
                foreach (var member in StaticMembers(ownership))
                    if (TryResolveStaticBinding(member, ownership, out string? target))
                        staticRoots.Add(target);
            foreach (var root in ConstructionRoots(ownership))
                staticRoots.Add(root.valueId);
            for (int index = 0; index < valueIds.Count; index++)
                pending.Enqueue(valueIds[index]);
            var store = GetWritableStore(ownership);
            string? rootValueId = data.members.TryGetValue(RootMemberId(ownership), out var rootMember)
                ? rootMember.valueId : null;
            while (pending.Count != 0)
            {
                string id = pending.Dequeue();
                if (!visited.Add(id))
                    continue;
                if (id == live || rootValueId is not null && rootValueId == id
                    || authoredStorageRoots.TryGetValue(id, out var rootOwnership) && rootOwnership == ownership
                    || defaults?.Contains(id) == true || staticRoots.Contains(id)
                    || candidateReadPlan is not null && BindsValue(candidateReadPlan, ownership, id))
                    return false;
                if (IsAuthoredClassOwnedBy(id, ownership) && !ReleasesEntry(ownership, id))
                    return false;
                if (store.values.TryGetValue(id, out var stored)
                    && !string.IsNullOrEmpty(stored.mapKey) && !loadedPartitionRowIds.ContainsKey(stored.mapKey!))
                    return false;
                if (IsVirtualStorageBoundary(id, ownership, out _))
                    return false;

                if ((TryGetWritableValue(ownership, id, out MemberValue? row)
                        || TryGetOverlaidValue(ownership, id, out row)) && EffectiveContainer(row) is { Length: > 0 } container)
                    pending.Enqueue(container);
                // The collector treats all ids in a live expansion as edges
                // from its root, in addition to ordinary class-field links.
                if (TryFootprintRoot(id, out var expansionRoot)
                    && virtualValueIdsByRoot.TryGetValue(expansionRoot, out var expansionIds)
                    && expansionIds.Contains(id)
                    && !CandidateSeversVirtualId(id, expansionRoot)
                    && (!TryResolveVirtualOwnership(id, out var expandedOwnership) || expandedOwnership == ownership))
                    pending.Enqueue(expansionRoot);
                parents.Clear();
                CollectPlacementParents(id, parents);
                if (candidateReadPlan is not null)
                    candidateReadPlan.CollectParentCandidates(id, parents);
                if (candidateReplay is not null)
                {
                    // A proposed value graph has no complete incoming-edge index.
                    // A placement alone only describes a slot: an override can
                    // detach its old value while retaining that placement.
                    if (candidateReplay.Values.ContainsKey(id)
                        || candidateReplay.Allocations.ContainsKey(id))
                        return false;
                    if (candidateReplay.Placements.TryGetValue(id, out var proposedPlacement))
                    {
                        parents.Add(proposedPlacement.parentValueId);
                        // Other proposed rows have no committed reverse index.
                        // A reference outside this slot still needs the full walk.
                        foreach (var proposed in candidateReplay.Values)
                            if (proposed.Key != proposedPlacement.parentValueId
                                && NeoCollections.ContainsId(PlacementChildIds(proposed.Value), id))
                                return false;
                        foreach (var proposed in candidateReplay.ClassChildren)
                            if (proposed.Key != proposedPlacement.parentValueId && proposed.Value.ContainsValue(id))
                                return false;
                    }
                    candidateReplay.CollectParents(id, parents);
                    // The replay hides a placement by its root, the collector
                    // a parent's links by the parent's own root. Offer the
                    // committed parent too; its link test below decides.
                    if (TryCommittedPlacement(id, out var committedPlacement))
                        parents.Add(committedPlacement.parentValueId);
                }
                foreach (string parentId in parents)
                {
                    if (OtherStoreRecipeNames(ownership, parentId, id))
                        return false;
                    if (!TryGetOverlaidValue(ownership, parentId, out MemberValue? parent) || parent.IsRemoved)
                        continue;
                    if (parent is ObjectMemberValue obj)
                    {
                        // The row's own class types most links; inferring its member,
                        // which can walk far, only adds generic, dictionary and
                        // class-less ones. A link either finds is admitted. A
                        // placement alone is no edge: a cleared override keeps
                        // its slot's placement, but the collector follows only
                        // the parent's virtual class-child links.
                        if (ConstructorArgsReference(obj, id)
                            || obj.value is not null && (OwnsChildLink(obj, null, id, ownership, membership)
                                || OwnsChildLink(obj, TryInferMemberForValueId(parentId, out var inferred) ? inferred : null, id, ownership, membership)
                                || TryResolveVirtualClassChildren(parentId, out var links) && links.ContainsValue(id)
                                    && !CandidateSeversVirtualId(id, parentId)))
                            pending.Enqueue(parentId);
                    }
                    else if (parent is ArrayMemberValue { value: not null } array && membership.Holds(array.value, id))
                    {
                        if (TryInferMemberForValueId(parentId, out var member)
                            && member is LookupMember or EnumMember or DialogueLookupMember)
                            continue;
                        pending.Enqueue(parentId);
                    }
                }
            }
            return true;
        }

        /// <summary>
        /// Whether the write being prepared takes an entry out of its
        /// collection. An authored entry's own row still names that collection.
        /// </summary>
        private bool ReleasesEntry(NeoValueOwnership ownership, string id) =>
            candidateReadPlan?.HeldBy is { } batch
            && batch.TryGetEntryParent(ownership, id, out string? parentId) && parentId is null;

        private static bool BindsValue(NeoWritePlan plan, NeoValueOwnership ownership, string valueId)
        {
            foreach (var binding in plan.Bindings)
            {
                if (binding.Key.ownership == ownership && binding.Value.valueId == valueId)
                    return true;
            }
            return false;
        }

        private bool OwnsChildLink(ObjectMemberValue obj, Member? parentMember, string childId, NeoValueOwnership ownership,
            CollectionMembership membership)
        {
            // Match the id first, so only the linking key resolves its member.
            if (obj.HasField(childId)
                && TryResolveDictionaryKeyMember(parentMember, obj) is Member keyMember
                && ChildOwnership(keyMember, ownership) == ownership)
                return true;
            if (membership.Holds(obj, childId))
                foreach (var pair in new ObjectMemberValue.StoredFields(obj))
                {
                    if (pair.Value == childId
                        && TryResolveOwnedChildMember(obj, parentMember, pair.Key) is { } member
                        && ChildOwnership(member, ownership) == ownership)
                        return true;
                }
            foreach (var link in EnumerateConstructorSettledAggregateLinks(obj, parentMember))
            {
                if (link.valueId == childId && ChildOwnership(link.member, ownership) == ownership)
                    return true;
            }
            return false;
        }

        // Authored rows whose class declares a writable storage are reachability
        // roots. Both inputs (authored rows, class storage declarations) are
        // immutable between schema/partition changes, which reset this alongside
        // the value inference index.
        private Dictionary<NeoValueOwnership, List<string>>? authoredClassOwnedRoots;

        private List<string> AuthoredClassOwnedRoots(NeoValueOwnership ownership)
        {
            if (authoredClassOwnedRoots is null)
            {
                authoredClassOwnedRoots = new Dictionary<NeoValueOwnership, List<string>>();
                foreach (var row in data.values.Values)
                {
                    if (row is ObjectMemberValue obj
                        && obj.classId is string runtimeClassId
                        && TryResolveSchemaClassAllowedOwnership(runtimeClassId, out NeoValueOwnership typeOwnership))
                    {
                        if (!authoredClassOwnedRoots.TryGetValue(typeOwnership, out var ids))
                            authoredClassOwnedRoots[typeOwnership] = ids = new List<string>();
                        ids.Add(row.id);
                    }
                }
            }
            return authoredClassOwnedRoots.TryGetValue(ownership, out var roots) ? roots : new List<string>();
        }

#if NEO_COMPOSE_PROFILING
        private static readonly Unity.Profiling.ProfilerMarker ReachabilityMarker = new("NeoCompose.Values.Reachability");
#endif

        private HashSet<string> BuildReachableWritableValueIds(NeoValueOwnership ownership, bool includeOtherStoreInputs = true)
        {
#if NEO_COMPOSE_PROFILING
            using var marker = ReachabilityMarker.Auto();
#endif
            // Sparse stable-id overlay: reachability is rooted at the save/session
            // root member's authored value id (a write shadows that id in
            // place), then walks the overlaid graph. There is no override map.
            var reachable = new HashSet<string>();
            if (data.members.TryGetValue(RootMemberId(ownership), out var rootMember)
                && rootMember.valueId is not null)
            {
                MarkReachableValue(ownership, rootMember.valueId, reachable);
            }
            // Class-owned members are independent roots. Resolve through the
            // selected Save/Session binding layer so a rebound graph remains
            // live while an overwritten or tombstoned target becomes eligible
            // for ordinary orphan collection.
            foreach (Member staticMember in StaticMembers(ownership))
            {
                if (TryResolveStaticBinding(staticMember, ownership, out string? staticValueId))
                {
                    MarkReachableValue(
                        ownership,
                        staticValueId,
                        reachable,
                        staticMember);
                }
            }
            foreach (var root in ConstructionRoots(ownership))
            {
                if (!TryGetMember(root.memberId, out Member? constructed))
                    continue;
                var environment = NeoInterfaceDispatch.Of(this).Environment(root.construction);
                MarkReachableValue(
                    ownership,
                    root.valueId,
                    reachable,
                    NeoGenericResolution.SubstituteMember(this, constructed, environment));
            }
            // Only storage boundaries are independent roots. Owned descendants
            // must remain reachable through their current parent/container.
            foreach (var pair in authoredStorageRoots)
            {
                if (pair.Value == ownership)
                {
                    MarkReachableValue(ownership, pair.Key, reachable);
                }
            }
            // P75: the authored map above is built from stored bodies, but a
            // collapse-stamped row omits construction-equal keys — a save-
            // storage slot under an asset instance (an Outpost's
            // OutpostSaveData) exists only in the virtual index. Its ids are
            // reachable exactly because their root is live; without this seed
            // the sweep reported every pin written under such a slot as
            // unlinked and the collector would delete the player's writes.
            foreach (var boundary in VirtualStorageBoundaries(ownership))
            {
                MarkReachableValue(ownership, boundary.valueId, reachable, boundary.member);
            }
            foreach (string rowId in AuthoredClassOwnedRoots(ownership))
            {
                if (!ReleasesEntry(ownership, rowId))
                    MarkReachableValue(ownership, rowId, reachable);
            }
            if (includeOtherStoreInputs)
                MarkOtherStoreConstructorInputs(ownership, reachable);
            ExpandContainmentReachability(ownership, reachable, new Queue<string>(reachable));
            // Storage partitions: overlay rows stamped into a partition that
            // is NOT currently loaded cannot be judged — their containment
            // container (and the rest of the authored subtree anchoring them)
            // is not in memory. Keep them, with what they own; reachability
            // re-applies normally once the partition loads. They come last:
            // the walk above knows the type of each row it reaches.
            var kept = new Queue<string>();
            var store = GetWritableStore(ownership);
            foreach (var row in store.values.Values)
            {
                if (string.IsNullOrEmpty(row.mapKey))
                    continue;
                if (loadedPartitionRowIds.ContainsKey(row.mapKey!))
                    continue;
                MarkReachableValue(ownership, row.id, reachable, newlyReachable: kept);
            }
            if (ownership == PersistedOwnership && OwnersCanLoad)
            {
                // Older saves can hold rows of an object in one of those
                // partitions under another stamp, or none. Keep them for it.
                Dictionary<string, string>? parentByValueId = null;
                var unresolvedOwners = new Dictionary<string, bool>();
                foreach (string id in store.values.Keys)
                    if (!reachable.Contains(id) && HasUnresolvedOwner(id,
                            parentByValueId ??= BuildParentByValueId(NeoCollections.Snapshot(store.values.Values)), unresolvedOwners))
                        MarkReachableValue(ownership, id, reachable, newlyReachable: kept);
            }
            ExpandContainmentReachability(ownership, reachable, kept);
            return reachable;
        }

        /// <summary>
        /// Containment is a reachability edge (spec §1.6): a member row of an
        /// unordered list is reachable iff its container row is reachable AND
        /// the container's resolved value is <c>[]</c> (present). Removal
        /// tombstones at member ids are reachable whenever their container is
        /// — they are the durable record that an authored member was removed
        /// and must survive GC. Live member rows behind a null container are
        /// anomalies per the cascade rule and stay collectable. Members may
        /// themselves own containers, so newly reached rows are
        /// queued and each reachable container is expanded once.
        /// </summary>
        private void ExpandContainmentReachability(
            NeoValueOwnership ownership,
            HashSet<string> reachable,
            Queue<string> pendingContainers)
        {
            var store = GetWritableStore(ownership);
            var (storeByContainer, _) = MembershipMaps(ownership);
            var expandedContainers = new HashSet<string>();
            while (pendingContainers.Count > 0)
            {
                string containerId = pendingContainers.Dequeue();
                if (!expandedContainers.Add(containerId))
                    continue;
                if (!authoredEntriesByContainer.ContainsKey(containerId)
                    && !storeByContainer.ContainsKey(containerId)
                    && (candidateReadPlan is null || !NeoCollections.HasItems(candidateReadPlan.ContainerCandidates(containerId))))
                {
                    continue;
                }
                bool containerPresent =
                    TryGetOverlaidValue(ownership, containerId, out ArrayMemberValue? containerRow)
                    && containerRow.value is not null;

                var memberIds = new HashSet<string>(EnumerateContainerMemberIds(ownership, storeByContainer, containerId));
                if (candidateReadPlan is not null)
                    memberIds.UnionWith(candidateReadPlan.ContainerCandidates(containerId));
                foreach (string memberId in memberIds)
                {
                    bool isTombstone =
                        store.values.TryGetValue(memberId, out var overlayRow)
                        && overlayRow.IsRemoved;
                    if (isTombstone)
                    {
                        if (reachable.Add(memberId))
                        {
                            pendingContainers.Enqueue(memberId);
                        }
                        continue;
                    }
                    if (!containerPresent || reachable.Contains(memberId))
                        continue;
                    MarkReachableValue(
                        ownership,
                        memberId,
                        reachable,
                        null,
                        pendingContainers);
                }
            }
        }

        private IEnumerable<string> EnumerateContainerMemberIds(
            NeoValueOwnership ownership,
            Dictionary<string, HashSet<string>> storeByContainer,
            string containerId)
        {
            var store = GetWritableStore(ownership);
            var emitted = new HashSet<string>();
            if (authoredEntriesByContainer.TryGetValue(containerId, out var authoredMembers))
            {
                foreach (var id in authoredMembers)
                {
                    if (store.values.TryGetValue(id, out var overlayRow))
                    {
                        // Both removal markers and NoContainer suppress the authored
                        // entry. Collecting either would put it back in the list.
                        if (overlayRow.IsRemoved || overlayRow.containerId == MemberValue.NoContainer)
                        {
                            if (emitted.Add(id))
                                yield return id;
                            continue;
                        }
                        if (overlayRow.containerId != null)
                            continue;
                    }
                    if (!ReleasesEntry(ownership, id) && emitted.Add(id))
                        yield return id;
                }
            }
            if (storeByContainer.TryGetValue(containerId, out var storeMembers))
            {
                foreach (var id in storeMembers)
                {
                    if (emitted.Add(id))
                        yield return id;
                }
            }
        }

        private void MarkReachableValue(
            NeoValueOwnership ownership,
            string valueId,
            HashSet<string> reachable,
            Member? sourceMember = null,
            Queue<string>? newlyReachable = null)
        {
            var pending = new Queue<(string valueId, Member? member)>();
            pending.Enqueue((valueId, sourceMember));
            while (pending.Count > 0)
            {
                var current = pending.Dequeue();
                if (!reachable.Add(current.valueId))
                    continue;
                newlyReachable?.Enqueue(current.valueId);
                if (TryGetWritableValue(ownership, current.valueId, out MemberValue? stored)
                    && stored.IsRemoved)
                    continue;
                // P75 sparse spines are a reachability edge that no stored
                // body carries: a write under an omitted Class member adopts
                // the deterministic virtual id WITHOUT linking key -> id into
                // the parent. Walking only stored bodies therefore judges
                // every such override unlinked and the collector deletes the
                // user's write. The virtual index is that missing edge, and it
                // has to be followed BEFORE the store lookup below, because a
                // purely virtual spine row is in neither store.
                //
                // Link edges carry their MEMBER, resolved from the parent's
                // class schema: a virtual-linked child sits at a v5 id no raw
                // body names, so TryInferMemberForValueId cannot type it — and
                // an untyped dictionary/list container enumerates no entries,
                // which orphaned every memory record written under a virtual
                // DialogueMemories container.
                foreach (var virtualChild in EnumerateVirtualReachableChildLinks(
                    ownership,
                    current.valueId))
                {
                    NeoValueOwnership childOwnership =
                        ChildOwnership(virtualChild.member, ownership);
                    if (childOwnership != ownership)
                        continue;
                    pending.Enqueue((virtualChild.valueId, virtualChild.member));
                }
                if (!TryGetOverlaidValue(ownership, current.valueId, out MemberValue? val))
                {
                    continue;
                }
                Member? currentMember = current.member;
                currentMember ??= TryInferMemberForValueId(
                    current.valueId,
                    out Member? inferredMember)
                        ? inferredMember
                        : null;
                foreach (var child in EnumerateOwnedChildLinks(val, currentMember))
                {
                    NeoValueOwnership childOwnership =
                        ChildOwnership(child.member, ownership);
                    if (childOwnership == ownership)
                    {
                        pending.Enqueue((child.valueId, child.member));
                    }
                }
                foreach (var dependency in EnumerateConstructorDependencyLinks(val, ownership))
                    pending.Enqueue((dependency.id, dependency.member));
            }
        }

        private void CaptureSaveDiagnostics(NeoTimestamp savedAt)
        {
            if (!SaveOptions.DiagnosticsEnabled)
            {
                PersistedData.platforms = null;
                PersistedData.systems = null;
                PersistedData.inputDevices = null;
                return;
            }

            PersistedData.platforms ??= new List<GameRuntimePlatform>();
            PersistedData.systems ??= new List<GameSystemInfo>();
            PersistedData.inputDevices ??= new List<GameInputDeviceInfo>();

            UpsertPlatform(PersistedData.platforms, CaptureRuntimePlatform(), savedAt);
            UpsertSystem(PersistedData.systems, CaptureSystemInfo(), savedAt);
            foreach (var device in CaptureInputDevices())
            {
                UpsertInputDevice(PersistedData.inputDevices, device, savedAt);
            }
        }

        private static GameRuntimePlatform CaptureRuntimePlatform()
        {
            return new GameRuntimePlatform
            {
                kind = Application.platform.ToString(),
            };
        }

        private static GameSystemInfo CaptureSystemInfo()
        {
            return new GameSystemInfo
            {
                deviceType = SystemInfo.deviceType.ToString(),
                deviceModel = SystemInfo.deviceModel ?? "",
                deviceName = SystemInfo.deviceName ?? "",
                operatingSystem = SystemInfo.operatingSystem ?? "",
            };
        }

        private static List<GameInputDeviceInfo> CaptureInputDevices()
        {
            var devices = new List<GameInputDeviceInfo>();
            CaptureLegacyInputDevices(devices);
            CaptureInputSystemDevices?.Invoke(devices);
            return devices;
        }

        private static void CaptureLegacyInputDevices(List<GameInputDeviceInfo> devices)
        {
#if ENABLE_LEGACY_INPUT_MANAGER
            var names = Input.GetJoystickNames();
            for (int i = 0; i < names.Length; i++)
            {
                var name = names[i] ?? "";
                if (string.IsNullOrWhiteSpace(name)) continue;
                devices.Add(new GameInputDeviceInfo
                {
                    source = "legacy-input",
                    kind = "joystick",
                    name = name,
                    displayName = name,
                    layout = "",
                    manufacturer = "",
                    product = "",
                    slot = i,
                });
            }
#endif
        }

        // The optional Input System assembly registers a typed reader when installed.
        internal static System.Action<List<GameInputDeviceInfo>>? CaptureInputSystemDevices
        {
            get; set;
        }

        internal static string InferInputDeviceKind(string layout)
        {
            if (layout.IndexOf("gamepad", System.StringComparison.OrdinalIgnoreCase) >= 0)
                return "gamepad";
            if (layout.IndexOf("joystick", System.StringComparison.OrdinalIgnoreCase) >= 0)
                return "joystick";
            if (layout.IndexOf("keyboard", System.StringComparison.OrdinalIgnoreCase) >= 0)
                return "keyboard";
            if (layout.IndexOf("mouse", System.StringComparison.OrdinalIgnoreCase) >= 0)
                return "mouse";
            if (layout.IndexOf("touch", System.StringComparison.OrdinalIgnoreCase) >= 0)
                return "touch";
            return "unknown";
        }

        private static void UpsertPlatform(List<GameRuntimePlatform> platforms, GameRuntimePlatform next, NeoTimestamp savedAt)
        {
            var match = platforms.Find(existing => existing.kind == next.kind);
            if (match == null)
            {
                next.lastSavedAt = savedAt;
                platforms.Add(next);
                return;
            }
            match.lastSavedAt = savedAt;
        }

        private static void UpsertSystem(List<GameSystemInfo> systems, GameSystemInfo next, NeoTimestamp savedAt)
        {
            var match = systems.Find(existing =>
                existing.deviceType == next.deviceType
                && existing.deviceModel == next.deviceModel
                && existing.deviceName == next.deviceName
                && existing.operatingSystem == next.operatingSystem);
            if (match == null)
            {
                next.lastSavedAt = savedAt;
                systems.Add(next);
                return;
            }
            match.lastSavedAt = savedAt;
        }

        private static void UpsertInputDevice(List<GameInputDeviceInfo> devices, GameInputDeviceInfo next, NeoTimestamp savedAt)
        {
            var match = devices.Find(existing =>
                existing.source == next.source
                && existing.kind == next.kind
                && existing.name == next.name
                && existing.displayName == next.displayName
                && existing.layout == next.layout
                && existing.manufacturer == next.manufacturer
                && existing.product == next.product
                && existing.slot == next.slot);
            if (match == null)
            {
                next.lastSavedAt = savedAt;
                devices.Add(next);
                return;
            }
            match.lastSavedAt = savedAt;
        }

        /// <summary>
        /// Adopts the loader-resolved active-save content, or builds save defaults
        /// from the schema when there is nothing to load (a brand-new draft, or
        /// content that failed to parse). Persistence is the loader's job — nothing
        /// is written here; the first <see cref="CommitAsync"/> persists the draft.
        /// </summary>
        private static ProjectSaveData? ReadSave(string? content)
        {
            if (string.IsNullOrEmpty(content))
                return null;
            try
            {
                return ParseSave(content!);
            }
            catch (NeoUnsupportedSaveFormatException)
            {
                throw;
            }
            catch (System.Exception exception)
            {
                Debug.LogError(exception);
                return null;
            }
        }

        [MemberNotNull(nameof(saveData), nameof(userData))]
        private bool LoadSaveDataOrDefault(ProjectSaveData? parsed)
        {
            writableLookupBindingsByField = null;
            writableLookupBindingRows.Clear();
            // `DeserializeSaveData` returns null on empty/whitespace without throwing,
            // so a null/empty resolution still needs the default-build fallback.
            ProjectSaveData loaded = parsed ?? BuildDefaultSaveData();
            // The layer this client doesn't persist stays an empty store.
            if (IsUserClient)
            {
                userData = loaded;
                saveData = BuildDefaultSessionData();
            }
            else
            {
                saveData = loaded;
                userData = BuildDefaultSessionData();
            }
            sessionChangeListeners.Clear();
            InvalidateSharedEvaluationContext();
            loaded.values ??= new();
            loaded.staticBindings ??= new();
            return parsed is not null;
        }
    }

    /// <summary>What assigning a value to a static record's leaf did.</summary>
    internal enum NeoShadowImport
    {
        /// <summary>The leaf already held the value.</summary>
        Unchanged,
        /// <summary>A copy replaced the leaf; the source stays where it was.</summary>
        Copied,
        /// <summary>The source's root moved onto the leaf, so its references retarget.</summary>
        Moved,
    }
}
