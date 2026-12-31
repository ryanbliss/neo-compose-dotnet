// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
        private const string VirtualValueNamespace =
            "3e8ca0b3-e3f1-5d5f-bf2f-6ab5ee3896d0";

        private static readonly byte[] VirtualNamespaceBytes = CreateNamespaceBytes(VirtualValueNamespace);
        private static readonly byte[] MemberValueNamespaceBytes = CreateNamespaceBytes("7f2b9c14-58d6-5a07-b3e1-4c9d0a6f8b25");

        private static byte[] CreateNamespaceBytes(string value)
        {
            byte[] bytes = new Guid(value).ToByteArray();
            // Guid stores its first three fields in little-endian order. UUIDv5
            // hashes the namespace in network byte order.
            Array.Reverse(bytes, 0, 4);
            Array.Reverse(bytes, 4, 2);
            Array.Reverse(bytes, 6, 2);
            return bytes;
        }

        /// <summary>
        /// Convergence bound for the re-entrant replay loop. Each pass is a
        /// full project replay; more than a handful means the graph is not
        /// settling rather than that the project is large.
        /// </summary>
        private bool isInitializingVirtualInstanceValues;
        private bool isReplayingVirtualInstance;

        // P130 §2. What each root this load replayed installed, for a root
        // that left no virtual row, as one whose rows are all stored does.
        // Nothing else records that such a root ran, so it would replay again
        // for every constructor that reads it, and once more in its own turn.
        private readonly Dictionary<string, PreparedVirtualExpansion> replayedEmptyRoots = new(StringComparer.Ordinal);

        /// <summary>
        /// P130 §2. Whether a root's expansion is installed, or this load
        /// replayed it, it has none, and the client still holds what that
        /// replay placed. A containing root that replayed since may have
        /// placed the root's children provisionally, and then the root
        /// replays again to place them itself. With
        /// <see cref="VerifiesReplayShortcuts"/> it always replays again,
        /// and must leave what the client held.
        /// </summary>
        private bool HasReplayedVirtualRoot(ObjectMemberValue root) =>
            virtualValueIdsByRoot.ContainsKey(root.id)
            || (!VerifiesReplayShortcuts && StillHoldsReplay(root));

        private bool StillHoldsReplay(ObjectMemberValue root) =>
            replayedEmptyRoots.TryGetValue(root.id, out PreparedVirtualExpansion? expansion)
            && ReferenceEquals(expansion.Root, root)
            && StillHolds(expansion);

        /// <summary>Whether a replay that installs only links and placements can stand for every later replay of its root.</summary>
        private static bool InstallsOnlyPlacements(PreparedVirtualExpansion expansion)
        {
            if (expansion.Values.Count != 0 || expansion.Nested.Count != 0 || expansion.Boundary is not null
                || expansion.ListenerDefaults.Count != 0 || expansion.SavedValues is not null || expansion.IdentitySensitive)
            {
                return false;
            }
            foreach (VirtualClassPlacement placement in expansion.Placements.Values)
            {
                if (placement.rootId != expansion.Root.id)
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Whether the installed child links, placements and footprint still
        /// match the expansion. Leaf values can change independently.
        /// </summary>
        private bool StillHolds(PreparedVirtualExpansion expansion)
        {
            string rootId = expansion.Root.id;
            virtualClassParentIdsByRoot.TryGetValue(rootId, out Dictionary<string, NeoValueOwnership>? parentIds);
            if ((parentIds?.Count ?? 0) != expansion.ClassChildren.Count)
                return false;
            foreach (var pair in expansion.ClassChildren)
            {
                if (parentIds is null || !parentIds.TryGetValue(pair.Key, out var owner)
                    || owner != expansion.ClassParentOwnership[pair.Key]
                    || !virtualClassChildren.TryGetValue(pair.Key, out Dictionary<string, string>? held)
                    || (!ReferenceEquals(held, pair.Value) && !SameChildren(held, pair.Value)))
                {
                    return false;
                }
            }
            virtualClassChildIdsByRoot.TryGetValue(rootId, out HashSet<string>? childIds);
            if ((childIds?.Count ?? 0) != expansion.Placements.Count)
                return false;
            foreach (var pair in expansion.Placements)
            {
                if (childIds?.Contains(pair.Key) != true
                    || !TryCommittedPlacement(pair.Key, out VirtualClassPlacement held)
                    || !SamePlacement(held, pair.Value))
                {
                    return false;
                }
            }
            if (!virtualFootprintByRoot.TryGetValue(rootId, out HashSet<string>? footprint))
                return expansion.Footprint.Count == 0;
            if (!ReferenceEquals(footprint, expansion.Footprint) && !footprint.SetEquals(expansion.Footprint))
                return false;
            foreach (string id in footprint)
            {
                // InstallVirtualFootprint maps an id to this root unless the
                // id is a root with a footprint of its own.
                bool owns = TryFootprintRoot(id, out string? owner) && owner == rootId;
                if (owns != (id == rootId || !virtualFootprintByRoot.ContainsKey(id)))
                    return false;
            }
            return true;
        }

        private static bool SameChildren(Dictionary<string, string> held, Dictionary<string, string> installed)
        {
            if (held.Count != installed.Count)
                return false;
            foreach (var pair in installed)
            {
                if (!held.TryGetValue(pair.Key, out string? id) || id != pair.Value)
                    return false;
            }
            return true;
        }

        private static bool SamePlacement(VirtualClassPlacement held, VirtualClassPlacement installed) =>
            held.rootId == installed.rootId
            && held.path == installed.path
            && held.parentValueId == installed.parentValueId
            && held.identity == installed.identity
            && held.identityScope?.Id == installed.identityScope?.Id
            && held.schemaKey == installed.schemaKey
            && ReferenceEquals(held.member, installed.member)
            && held.ownership == installed.ownership
            && held.parentOwnership == installed.parentOwnership;

        private readonly ConstructionStack replayingVirtualRootIds = new();

        /// <summary>
        /// Roots under construction, outermost first. A root that reenters
        /// its own construction names the path that led back to it.
        /// </summary>
        private sealed class ConstructionStack
        {
            private readonly List<ObjectMemberValue> order = new();
            private readonly HashSet<string> active = new(StringComparer.Ordinal);

            internal bool Contains(string id) => active.Contains(id);

            internal void Enter(NeoClient client, ObjectMemberValue root)
            {
                if (active.Add(root.id))
                {
                    order.Add(root);
                    return;
                }
                throw Cycle(client, root);
            }

            private InvalidOperationException Cycle(NeoClient client, ObjectMemberValue root)
            {
                int start = order.FindIndex(entry => entry.id == root.id);
                var path = new List<string>();
                for (int i = Math.Max(0, start); i < order.Count; i++)
                    path.Add($"{client.ClassLabel(order[i].classId)} '{order[i].id}'");
                path.Add($"{client.ClassLabel(root.classId)} '{root.id}'");
                return new InvalidOperationException($"Sparse constructor dependency cycle: {string.Join(" -> ", path)}.");
            }

            internal void Remove(string id)
            {
                if (!active.Remove(id))
                    return;
                int index = order.Count - 1;
                while (index >= 0 && order[index].id != id)
                    index--;
                order.RemoveAt(index);
            }
        }

        private string ClassLabel(string? classId) =>
            classId is not null && data.classes.TryGetValue(classId, out var schemaClass) && schemaClass is not null
                ? schemaClass.name
                : classId ?? "object";
        private string? replayingVirtualInstanceRootId;
        private string? replayingVirtualInstanceClassId;
        private IReadOnlyDictionary<string, TypeBinding>?
            replayingVirtualInstanceClassArguments;
        private IReadOnlyDictionary<string, TypeBinding>?
            replayingVirtualInstanceGenericBindings;

        /// <summary>
        /// True while a P75 sparse instance is replaying its construction.
        /// Replay completeness follows the WEB contract: the web's replay
        /// OMITS a required member it cannot construct (no declared default,
        /// no constructor coverage) and the sparse root's MATERIALIZED rows
        /// supply it in the overlay — merged completeness is what the
        /// server-side collapse verifier proved, not construction-only
        /// completeness. Constructed-graph validation consults this to relax
        /// exactly that check during replay, and nothing else.
        /// </summary>
        internal bool IsReplayingVirtualInstance => isReplayingVirtualInstance;

        internal string? ReplayingVirtualInstanceRootId =>
            replayingVirtualInstanceRootId;

        /// <summary>
        /// The closed generic context of the P75 root currently being replayed.
        /// A named variant constructs through its Initialize closure, so the
        /// constructor intrinsic is several frames below the replay call and
        /// cannot receive this placement context as an ordinary argument.
        /// </summary>
        internal bool TryGetReplayingVirtualInstanceClassContext(
            string classId,
            out IReadOnlyDictionary<string, TypeBinding>? classArguments,
            out IReadOnlyDictionary<string, TypeBinding>? storedGenericBindings)
        {
            classArguments = null;
            storedGenericBindings = null;
            if (!isReplayingVirtualInstance
                || replayingVirtualInstanceClassId != classId
                || replayingVirtualInstanceClassArguments is null)
            {
                return false;
            }
            classArguments = replayingVirtualInstanceClassArguments;
            storedGenericBindings = replayingVirtualInstanceGenericBindings;
            return true;
        }

        /// <summary>
        /// Tests run the placement walk even when a replay could skip it.
        /// The walk throws if it would change a replayed row.
        /// </summary>
        internal static bool VerifiesReplayShortcuts;

        private (string temporaryId, ObjectMemberValue durableRoot)? storedConstructorReplayRoot;

        internal StoredConstructorReplayRootScope BindStoredConstructorReplayRoot(ObjectMemberValue temporaryRoot)
        {
            var previous = storedConstructorReplayRoot;
            (string temporaryId, ObjectMemberValue durableRoot)? next = null;
            if (isReplayingVirtualInstance
                && temporaryRoot.classId == replayingVirtualInstanceClassId
                && replayingVirtualInstanceRootId is string durableId
                && TryGetReplayReference(durableId, out MemberValue? row)
                && row is ObjectMemberValue durableRoot
                && durableRoot.classId == temporaryRoot.classId)
            {
                next = (temporaryRoot.id, durableRoot);
            }
            storedConstructorReplayRoot = next;
            return new StoredConstructorReplayRootScope(this, previous);
        }

        internal readonly struct StoredConstructorReplayRootScope : IDisposable
        {
            private readonly NeoClient client;
            private readonly (string temporaryId, ObjectMemberValue durableRoot)? previous;

            internal StoredConstructorReplayRootScope(NeoClient client,
                (string temporaryId, ObjectMemberValue durableRoot)? previous)
            {
                this.client = client;
                this.previous = previous;
            }

            public void Dispose() => client.storedConstructorReplayRoot = previous;
        }

        internal string? StoredReplayDestinationValueId(string? temporaryRootId, string key, string? currentId, string? incomingId)
        {
            if (currentId is not null && currentId == incomingId)
                return currentId;
            if (!IsStoredReplayRoot(temporaryRootId))
                return currentId;
            string? stored = storedConstructorReplayRoot!.Value.durableRoot.value?.GetValueOrDefault(key);
            return stored is null || (stored == incomingId && !ClaimReplayPlacement(stored, ReplaySlot(temporaryRootId!, key)))
                ? currentId
                : stored;
        }

        internal static string ReplaySlot(string parentRowId, string key) => parentRowId + "\n" + key;

        /// <summary>
        /// P75. Whether <paramref name="temporaryRootId"/> is the temporary
        /// root a stored constructor replay rebuilds the stored instance into.
        /// </summary>
        internal bool IsStoredReplayRoot(string? temporaryRootId)
            => storedConstructorReplayRoot is { } replay
                && isReplayingVirtualInstance
                && replay.temporaryId == temporaryRootId
                && replay.durableRoot.id == replayingVirtualInstanceRootId
                && replay.durableRoot.classId == replayingVirtualInstanceClassId;

        /// <summary>
        /// P75. The slot each value the replaying instance already owns was put
        /// back in during this replay, or null for a collection entry. That
        /// placement is the one the replay rebuilds, so it is stale once. A
        /// second placement elsewhere is an ordinary attachment, refused as
        /// the original construction refused it.
        /// </summary>
        private Dictionary<string, string?>? replayPlacedValueSlots;

        /// <summary>
        /// P75. Claims <paramref name="valueId"/>'s one replayed placement at
        /// <paramref name="slot"/>. False when an earlier write in this replay
        /// already put it somewhere else.
        /// </summary>
        internal bool ClaimReplayPlacement(string valueId, string? slot)
        {
            replayPlacedValueSlots ??= new Dictionary<string, string?>(StringComparer.Ordinal);
            if (replayPlacedValueSlots.TryGetValue(valueId, out string? claimed))
                return slot is not null && claimed == slot;
            replayPlacedValueSlots[valueId] = slot;
            return true;
        }

        internal bool IsReferenceOwnedByReplayingVirtualInstance(
            NeoValueOwnership ownership,
            string valueId)
        {
            if (!isReplayingVirtualInstance)
                return false;
            var visited = RentIdSet();
            try
            {
                while (visited.Add(valueId))
                {
                    string? parentValueId;
                    NeoValueOwnership parentOwnership;
                    if (!TryFindOwnedParent(ownership, valueId, out parentValueId, out parentOwnership))
                    {
                        // Constructor arguments in a detached clone still
                        // reside in Session before their declared tiers apply.
                        if (replayingVirtualInstanceRootId is string rootId
                            && candidateReadPlan?.Resolve(NeoValueOwnership.Session, rootId) is ObjectMemberValue root)
                            foreach (var link in EnumerateConstructorSettledAggregateLinks(root, includeMaterializedChildren: true))
                                if (link.valueId == valueId)
                                    return true;
                        return false;
                    }
                    if (parentValueId == replayingVirtualInstanceRootId)
                        return true;
                    if (parentValueId is null)
                        return false;
                    valueId = parentValueId;
                    ownership = parentOwnership;
                }
                return false;
            }
            finally { ReturnIdSet(visited); }
        }

        /// <summary>
        /// False until the client constructor has assigned Assets, Save, and
        /// Session. Replay evaluates constructor bodies whose context binds
        /// <c>root</c> through those members, so an expansion that runs
        /// earlier dereferences a null root: a world-grid member constructed
        /// inside the root tree loads its value partition, and the
        /// partition's eager per-row replay fired mid-construction. Until
        /// this flips, partition loads merge their rows and leave replay to
        /// the constructor's own full <see cref="InitializeVirtualInstanceValues"/>
        /// pass, which scans <c>data.values</c> and therefore covers them.
        /// </summary>
        private bool virtualInstanceReplayReady;

        private int awaitingVirtualInstanceChildDepth;
        // Constructor replay publishes a temporary Session graph before all
        // member initializers have run. Only rows allocated in this
        // scope may defer a missing computed child; a preexisting sibling
        // read during the same initializer must keep its ordinary behavior.
        private HashSet<string>? replayingVirtualInstanceAllocatedSessionValueIds;

        internal bool IsAwaitingVirtualInstanceInitializers(
            ObjectMemberValue? row) =>
            (isReplayingVirtualInstance
                && row is not null
                && sessionValues.ContainsKey(row.id)
                && replayingVirtualInstanceAllocatedSessionValueIds is not null
                && replayingVirtualInstanceAllocatedSessionValueIds.Contains(row.id))
            // Replay also reaches rows that are NOT in the temporary Session
            // graph: an implicit construction delegates its content to the
            // placement declaration's authored default, and a variant-stamped
            // root resolves its variant graph, both of which are asset rows.
            // Those await their initializers for the whole replay, not just
            // from the moment replay published a temporary graph.
            || ((!virtualInstanceReplayReady || isReplayingVirtualInstance)
                && (awaitingVirtualInstanceChildDepth > 0
                    || (row is not null && IsStoredClassDefaultRoot(row))));

        internal VirtualInstanceChildConstructionScope EnterVirtualInstanceChildConstruction(
            ObjectMemberValue? row)
        {
            bool entered = IsAwaitingVirtualInstanceInitializers(row);
            if (entered)
                awaitingVirtualInstanceChildDepth++;
            return new VirtualInstanceChildConstructionScope(this, entered);
        }

        internal readonly struct VirtualInstanceChildConstructionScope : IDisposable
        {
            private readonly NeoClient? client;

            internal VirtualInstanceChildConstructionScope(
                NeoClient client,
                bool entered)
            {
                this.client = entered ? client : null;
            }

            public void Dispose()
            {
                if (client is null)
                    return;
                client.awaitingVirtualInstanceChildDepth--;
            }
        }

        /// <summary>
        /// Every row id one instance root's expansion touched — the virtual
        /// ids it minted AND the materialized ids that answered its nodes.
        /// This is the attribution a live apply needs: it turns "these rows
        /// changed" into "these roots have to be replayed", so the rest of the
        /// project keeps its index entries.
        /// </summary>
        private readonly Dictionary<string, HashSet<string>> virtualFootprintByRoot = new();

        // Only disjoint footprints participate. Track candidate pins rather than
        // their lifetimes: a stale candidate just misses the ordinary store probe.
        private readonly Dictionary<string, HashSet<string>> footprintPins = new();

        private void ForgetPins(string rootId)
        {
            if (footprintPins.Remove(rootId, out var pins))
                ReturnIdSet(pins);
        }

        private readonly HashSet<string> identitySensitiveExpansionRoots = new();

        private sealed class VirtualExpansionNode
        {
            internal MemberValue row = null!;
            internal Member member = null!;
            internal Member payloadMember = null!;
            internal string path = null!;
            internal string? schemaKey;
            internal string virtualId = null!;
            /// <summary>The authored row the node copies, or the argument it holds. Null for one its place names.</summary>
            internal string? source;
            internal string identity = null!;
            internal IdentityScope identityScope = null!;
            internal IdentityScope childScope = null!;
            internal string? effectiveId;
            internal NeoValueOwnership effectiveOwnership;
            internal VirtualExpansionNode? parent;
            /// <summary>This node, or the nearest one above it, whose member starts its own partition. Null in the root's.</summary>
            internal VirtualExpansionNode? partition;
            internal VirtualExpansionNode? comparerChild;
            internal ObjectMemberValue? independentRoot;
            // Leaves and the two unused child shapes share empty collections.
            private static readonly Dictionary<string, VirtualExpansionNode> EmptyMap = new();
            private static readonly List<VirtualExpansionNode> EmptyList = new();
            internal Dictionary<string, VirtualExpansionNode> classChildren = EmptyMap;
            internal List<VirtualExpansionNode> listChildren = EmptyList;
            internal Dictionary<string, VirtualExpansionNode> dictionaryChildren = EmptyMap;

            // Most nodes are leaves. A walk skips them rather than enumerate
            // three empty collections.
            internal bool HasChildren =>
                classChildren.Count != 0
                || listChildren.Count != 0
                || dictionaryChildren.Count != 0
                || comparerChild is not null;

            internal void Reset()
            {
                row = null!;
                member = null!;
                payloadMember = null!;
                path = null!;
                identity = null!;
                source = null;
                identityScope = null!;
                childScope = null!;
                virtualId = null!;
                schemaKey = null;
                effectiveId = null;
                effectiveOwnership = default;
                parent = null;
                partition = null;
                comparerChild = null;
                independentRoot = null;
                if (classChildren.Count != 0)
                    classChildren.Clear();
                if (listChildren.Count != 0)
                    listChildren.Clear();
                if (dictionaryChildren.Count != 0)
                    dictionaryChildren.Clear();
            }

            internal void EnsureListChildren(int capacity)
            {
                if (listChildren == EmptyList)
                    listChildren = new List<VirtualExpansionNode>(capacity);
            }

            internal void EnsureDictionaryChildren(int capacity)
            {
                if (dictionaryChildren == EmptyMap)
                    dictionaryChildren = new Dictionary<string, VirtualExpansionNode>(capacity);
            }

            internal void EnsureClassChildren(int capacity)
            {
                if (classChildren == EmptyMap)
                    classChildren = new Dictionary<string, VirtualExpansionNode>(capacity);
            }
        }

        // Only the inherited stores change on a move. Keep the address
        // shared while the candidate and the committed view coexist.
        internal sealed class VirtualAddress
        {
            internal string rootId = null!;
            internal string path = null!;
            internal string parentValueId = null!;
            internal string? identity;
            internal IdentityScope? identityScope;
            internal string? schemaKey;
            internal Member member = null!;
        }

        internal readonly struct VirtualClassPlacement
        {
            internal readonly VirtualAddress address;
            internal readonly NeoValueOwnership ownership;
            internal readonly NeoValueOwnership parentOwnership;

            internal VirtualClassPlacement(VirtualAddress address, NeoValueOwnership ownership, NeoValueOwnership parentOwnership)
            {
                this.address = address;
                this.ownership = ownership;
                this.parentOwnership = parentOwnership;
            }

            internal string rootId => address.rootId;
            internal string path => address.path;
            internal string parentValueId => address.parentValueId;
            internal string? identity => address.identity;
            internal IdentityScope? identityScope => address.identityScope;
            internal string? schemaKey => address.schemaKey;
            internal Member member => address.member;
        }

        /// <summary>
        /// P75 root eligibility. A row is a sparse instance root when it
        /// carries an arm of the creation-provenance stamp: an explicit
        /// <c>instanceConstructorId</c> (present even when its value is
        /// null &#8212; the implicit <c>new()</c>) or a selected variant.
        /// <c>constructorArgs</c> is not an arm: every writer stamps the
        /// constructor key beside the arguments, and the web restores
        /// historical bodies through the same convergence, so a row carrying
        /// arguments alone names no construction. This must answer exactly as
        /// the web's <c>isVirtualInstanceRootShape</c> does, or the same
        /// persisted row expands in the editor and renders unresolved in game.
        /// </summary>
        internal static bool IsVirtualInstanceRoot(MemberValue row)
        {
            return row.hasInstanceConstructorId
                || row.instanceVariantId is not null;
        }

        /// <summary>
        /// Writes the canonical P75 creation-provenance PAIR onto a row the
        /// runtime just constructed, so it is durably a sparse instance root
        /// and replays through <see cref="ExpandVirtualInstanceRoot"/> on
        /// every later load. The implicit <c>new()</c> stamps an explicit
        /// null constructor id (which serializes) alongside empty arguments.
        /// </summary>
        internal static void StampConstructionProvenance(
            ObjectMemberValue root,
            string? constructorId,
            Dictionary<string, JToken?> constructorArgs)
        {
            root.instanceConstructorId = constructorId;
            root.constructorArgs = constructorArgs;
        }

        /// <summary>
        /// A row of an unfinished construction and the store that holds it. A
        /// constructor that adds <c>this</c> to a saved collection moves its
        /// own rows out of Session before it returns.
        /// </summary>
        internal bool TryGetConstructedRow<T>(
            string valueId,
            [NotNullWhen(true)] out T? row,
            out NeoValueOwnership ownership) where T : MemberValue
        {
            ownership = NeoValueOwnership.Session;
            return TryGetValue(ownership, valueId, out row)
                || (TryGetValueOwnership(valueId, out ownership) && TryGetValue(ownership, valueId, out row));
        }

        /// <summary>
        /// <see cref="StampConstructionProvenance"/> on a constructed row
        /// already in the store. The placement index links a recipe to the
        /// rows its arguments name, so the row is relinked too.
        /// </summary>
        internal void StampLiveConstructionProvenance(
            ObjectMemberValue live,
            NeoValueOwnership ownership,
            string? constructorId,
            Dictionary<string, JToken?> constructorArgs)
        {
            using var metadataReads = SuppressValueReads();
            if (ownership != NeoValueOwnership.Session)
            {
                // The write also carries the argument rows into the root's store.
                var stamped = (ObjectMemberValue)CloneRowForWrite(live);
                StampConstructionProvenance(stamped, constructorId, constructorArgs);
                if (NeoTypeSources.PlaceConstructorArguments(this, stamped) is { } arguments)
                    SetWritableValues(NeoValueOwnership.Session, arguments);
                var plan = new NeoWritePlan(this);
                plan.Set(ownership, stamped, silent: true);
                plan.Commit();
                return;
            }
            // A replay's Session view includes scratch rows. Their links must
            // have the same lifetime as the rows, including on failed replay.
            if (candidateReplay is { } candidate && candidate.Allocations.TryGetValue(live.id, out var temporary)
                && ReferenceEquals(live, temporary))
                candidate.StampArguments(live, constructorId, constructorArgs);
            else
            {
                StampConstructionProvenance(live, constructorId, constructorArgs);
                IndexPlacementParent(NeoValueOwnership.Session, live);
            }
            if (NeoTypeSources.PlaceConstructorArguments(this, live) is { } placed)
                SetWritableValues(NeoValueOwnership.Session, placed);
        }

        /// <summary>
        /// Serializes one evaluated constructor argument into the creation
        /// data <see cref="MemberValue.constructorArgs"/> stores: literals
        /// stay literals, a constructed argument becomes the id of its
        /// materialized row, and structured runtime values keep their JSON
        /// shape. This is the exact inverse of
        /// <see cref="VirtualReplayArgument"/>.
        ///
        /// <para>The caller resolves the row id of the argument kinds replay
        /// reads back as an id — Class, Interface, List and Dictionary. A
        /// row-backed argument does not always arrive as a generated wrapper:
        /// once it has passed through the evaluator it is the plain record or
        /// array shape, which carries no id of its own. Serializing that shape
        /// would record the row's <i>contents</i> as the recipe, and replay
        /// would then rebuild the instance from a payload map instead of the
        /// row it was actually built from.</para>
        ///
        /// <para><paramref name="type"/> is the parameter's closed type. Floats
        /// write by it through <see cref="NeoStoredFloat"/>, so a float's -0,
        /// NaN and infinities keep their symbols and an int's -0 does not
        /// gain one; decimals write as canonical strings (P127 §12.1,
        /// §3.4).</para>
        /// </summary>
        internal static JToken? ConstructorArgumentToken(
            object? value,
            TypeInfo? type,
            string describeArgument)
        {
            switch (value)
            {
                case null:
                    return JValue.CreateNull();
                case JToken token:
                    return token.DeepClone();
                case string text:
                    return new JValue(text);
                case bool flag:
                    return new JValue(flag);
                // These runtime leaves have a fixed wire shape. Recording
                // constructor provenance need not rediscover it via reflection.
                case NeoVector3Value vector:
                    return new JObject { ["x"] = vector.x, ["y"] = vector.y, ["z"] = vector.z };
                case NeoVector2Value vector:
                    return new JObject { ["x"] = vector.x, ["y"] = vector.y };
                case NeoColorValue color:
                    return new JObject { ["r"] = color.r, ["g"] = color.g, ["b"] = color.b, ["a"] = color.a };
                case NeoVariantReference variant:
                    return JToken.FromObject(variant.ToStoredValue());
                case NeoMember member:
                    return member.value is null
                        ? JValue.CreateNull()
                        : new JValue(member.value.id);
                case NeoGeneratedClassValue generated:
                    return generated.valueId is null
                        ? JValue.CreateNull()
                        : new JValue(generated.valueId);
                case sbyte or byte or short or ushort or int or uint or long:
                    return new JValue(Convert.ToInt64(value));
                // An int can be -0 at runtime; only a float writes the symbol.
                case float or double when type?.type != MemberKind.Float:
                    return new JValue(Convert.ToDouble(value));
                case decimal exact:
                    return new JValue(NeoDecimalValues.Format(exact));
            }
            try
            {
                using var writer = new JTokenWriter();
                NeoStoredNumberJsonConverter.WriteTyped(writer, value, type, NeoStoredNumberJsonConverter.Serializer);
                return writer.Token;
            }
            catch (Exception error)
            {
                throw new InvalidOperationException(
                    $"Constructor argument {describeArgument} of runtime type '{NeoDiagnostic.FullNameOf(value)}' cannot be recorded as P75 creation data.",
                    error);
            }
        }

        private static long nextChildrenStamp;

        // A new generation belongs only to this parent. A dropped node
        // cannot validate a slot remembered against an earlier node at its id.
        internal long VirtualChildrenStamp(NeoValueNode? parent)
        {
            if (parent is not { live: true } || candidateReplay != null || isReplayingVirtualInstance
                || replayDefaultGraph != null || departedReads != DepartedReads.None && departedNodes.Count != 0)
                return -1;
            if (parent.childrenStamp == 0)
                parent.childrenStamp = System.Threading.Interlocked.Increment(ref nextChildrenStamp);
            return parent.childrenStamp;
        }

        private void ForgetChildLinks(string id)
        {
            if (ExistingValueNode(id) is { } parent)
                parent.childrenStamp = 0;
            ForgetAttachedChildLinks(id);
        }

        private void ForgetAttachedChildLinks(string id)
        {
            foreach (var save in attachedSaveClients)
                if (save.ExistingValueNode(id) is { } reader)
                    reader.childrenStamp = 0;
        }

        internal bool TryGetVirtualClassChildValueId(
            string parentValueId,
            string schemaKey,
            out string? childValueId)
        {
            childValueId = null;
            for (var graph = replayDefaultGraph; graph is not null; graph = graph.Parent)
                if (graph.TryGetChild(parentValueId, schemaKey, out childValueId))
                    return true;
            // Constructor bodies can read sparse shared catalog values that are
            // not constructor arguments. Resolve only the value actually read;
            // ordinary post-construction reads never trigger replay here.
            if (isReplayingVirtualInstance && !TryResolveVirtualClassChildren(parentValueId, out _))
                EnsureVirtualReplayArgumentReady(parentValueId);
            bool found = TryResolveVirtualClassChildren(
                    parentValueId,
                    out Dictionary<string, string>? children)
                && children.TryGetValue(schemaKey, out childValueId);
            // P130 §4. A stored row over a materialized class row keeps the
            // children it omits from the virtual row beneath it.
            if (!found
                && candidateReplay?.HiddenVirtualIds.Contains(parentValueId) != true
                && VirtualRow(parentValueId, out MemberValue? beneath)
                && beneath is ObjectMemberValue { value: { } fields })
                found = fields.TryGetValue(schemaKey, out childValueId);
            // An unchanged parent can still point to a nested constructor
            // whose defaults this candidate is rebuilding. Prepare that root
            // before the caller resolves its otherwise hidden logical id.
            if (found && candidateReplay?.AffectedRoots.Contains(childValueId!) == true
                && !replayingVirtualRootIds.Contains(childValueId!))
                EnsureVirtualReplayArgumentReady(childValueId!);
            return found;
        }

        /// <summary>
        /// Drops every Immutable key of a finished runtime construction's
        /// graph, at every depth, so those members read the replay's
        /// per-instance values exactly as they will after a reload. Returns
        /// the rows the dropped keys owned.
        /// </summary>
        internal IReadOnlyCollection<string> ReplayImmutableMembers(NeoValueOwnership ownership, string rootValueId)
        {
            var stored = GetWritableStore(ownership).values;
            List<ObjectMemberValue>? stripped = null;
            List<string>? childIds = null;
            var pending = new Stack<(string valueId, Member? member)>();
            var visited = new HashSet<string>(StringComparer.Ordinal);
            pending.Push((rootValueId, null));
            while (pending.Count != 0)
            {
                (string valueId, Member? member) = pending.Pop();
                if (!visited.Add(valueId) || !stored.TryGetValue(valueId, out MemberValue? row))
                    continue;
                if (row is not ObjectMemberValue { classId: not null, value: not null } instance)
                {
                    foreach (var link in EnumerateOwnedChildLinks(row, member))
                        pending.Push(link);
                    continue;
                }
                ObjectMemberValue? sparse = null;
                foreach (KeyValuePair<string, string> pair in instance.value)
                {
                    Member? child = TryResolveOwnedChildMember(instance, member, pair.Key);
                    if (child is null)
                        continue;
                    if (child.Storage != NeoMemberStorage.Immutable)
                    {
                        pending.Push((pair.Value, child));
                        continue;
                    }
                    // An authored value stays shared with the export.
                    if (data.values.ContainsKey(pair.Value))
                        continue;
                    sparse ??= (ObjectMemberValue)CloneRowForWrite(instance);
                    sparse.value!.Remove(pair.Key);
                    if (!string.IsNullOrEmpty(pair.Value))
                        (childIds ??= new List<string>()).Add(pair.Value);
                }
                if (sparse is null)
                    continue;
                // A member-wise row replays its own class initializers.
                if (!IsVirtualInstanceRoot(sparse))
                    StampConstructionProvenance(sparse, null, new Dictionary<string, JToken?>());
                (stripped ??= new List<ObjectMemberValue>()).Add(sparse);
            }
            if (stripped is null)
                return Array.Empty<string>();
            // Committing the sparse rows replays their roots, which serves the
            // dropped keys from the virtual layer.
            var plan = new NeoWritePlan(this);
            foreach (ObjectMemberValue sparse in stripped)
                plan.Set(ownership, sparse, silent: true);
            plan.Commit();
            if (childIds is null)
                return Array.Empty<string>();
            var removed = new List<string>();
            foreach (string childId in childIds)
                removed.AddRange(RemoveTemporaryWritableValueGraph(ownership, childId));
            return removed;
        }

        // Every declaration value is indexed under this one pseudo root, so a
        // full virtual rebuild retires them with the instance expansions.
        private const string ConstantDeclarationValuesRoot = "__neo_constant_declarations";
        // Null caches "no shared value": a member that is not a constant, or
        // a constant whose declared value is null.
        private readonly Dictionary<string, string?> constantDeclarationValueIds = new(StringComparer.Ordinal);
        // Every row of a shared declaration value.
        private readonly HashSet<string> constantDeclarationRowIds = new(StringComparer.Ordinal);

        /// <summary>
        /// Whether a stored key names a constant's own row that no longer
        /// exists. Saves from before 0.66.1 key each instance's replayed
        /// copy of its constants, which replay no longer creates, so such a
        /// key reads as absent.
        /// </summary>
        internal bool IsUnresolvedConstantKey(Member member, string valueId) =>
            !string.IsNullOrEmpty(valueId)
            && NeoGeneratedTypesSupport.MayBeConstant(member)
            && !TryGetValue(valueId, out MemberValue? _);

        /// <summary>
        /// The value a constant member reads on an instance that stores none.
        /// Its value is the same for every instance, so it is evaluated once
        /// per declaration and kept in the virtual layer as Asset data.
        /// </summary>
        internal string? ConstantDeclarationValueId(Member member)
        {
            // A member bound to its own value reads that binding.
            if (member.valueId is not null || !NeoGeneratedTypesSupport.MayBeConstant(member))
                return null;
            string identity = member.RuntimeDeclarationIdentity;
            if (constantDeclarationValueIds.TryGetValue(identity, out string? cached)
                && (cached is null || TryGetValue(cached, out MemberValue? _)))
            {
                return cached;
            }
            if (!NeoGeneratedTypesSupport.IsConstantMember(this, member))
            {
                constantDeclarationValueIds[identity] = null;
                return null;
            }
            var rows = new List<MemberValue>();
            string? valueId;
            using (var allocations = new ReplayAllocationScope(this))
            {
                valueId = NeoGeneratedTypesSupport.MaterializeDeclarationValue(this, member, rows);
                // Rows the initializer constructed belong to the value; the
                // scope reclaims them from Session.
                foreach (string allocated in allocations.Ids)
                    if (sessionData.values.TryGetValue(allocated, out MemberValue? row))
                        rows.Add(CloneRowForWrite(row));
            }
            foreach (MemberValue row in rows)
            {
                SetVirtualValue(row.id, row, NeoValueOwnership.Asset);
                SyncValueNode(row.id);
                TrackVirtualValue(ConstantDeclarationValuesRoot, row.id);
                constantDeclarationRowIds.Add(row.id);
                if (!string.IsNullOrEmpty(row.containerId))
                    AddMembership(virtualEntriesByContainer, virtualContainerByRow, row.id, row.containerId!);
            }
            // An initializer can return an authored row; it is shared too.
            if (valueId is not null && data.values.ContainsKey(valueId))
                constantDeclarationRowIds.Add(valueId);
            constantDeclarationValueIds[identity] = valueId;
            return valueId;
        }

        /// <summary>
        /// Rejects a write to a constant's shared value, which every instance
        /// reads. Like any <c>readonly</c> or Immutable value, it is set only
        /// at construction.
        /// </summary>
        internal void ThrowIfConstantWrite(string id)
        {
            if (constantDeclarationRowIds.Count != 0 && constantDeclarationRowIds.Contains(id))
            {
                throw new InvalidOperationException(
                    $"Value '{id}' is a constant member's shared value, which is set only at construction.");
            }
        }

        /// <summary>
        /// P75: replays sparse instance roots against the current declaration
        /// defaults, then indexes their omitted rows under deterministic ids.
        /// The replay graph is temporary Session data; only immutable read
        /// rows and parent/schema-key links survive this method.
        /// </summary>
        private void InitializeVirtualInstanceValues(bool failClosed = true)
        {
            foreach (var step in InitializeVirtualInstanceValuesSteps(failClosed))
            {
            }
        }

        /// <summary>
        /// P130 §2. Load materializes each root once, against the project
        /// definitions and persisted overrides already mounted. A constructor
        /// that reads another root constructs it on demand; nothing reruns to
        /// search for a fixed point.
        /// </summary>
        private IEnumerable<byte> InitializeVirtualInstanceValuesSteps(bool failClosed)
        {
            if (isInitializingVirtualInstanceValues)
                throw new InvalidOperationException("Virtual instance materialization reentered itself.");
            isInitializingVirtualInstanceValues = true;
            try
            {
                foreach (var step in InitializeVirtualInstanceValuesCore(failClosed))
                    yield return step;
            }
            finally
            {
                partitionRowsAwaitingReplay = null;
                FinishVirtualReplay();
            }
        }

        private void FinishVirtualReplay()
        {
            isInitializingVirtualInstanceValues = false;
            spareExpansion = null;
            replayedEmptyRoots.Clear();
            ReleaseReplayScratch();
            spareDefaultGraph = null;
            spareSavedValueScope = null;
            replayFrameFamily = null;
        }

        // Declarations belong to a load or change batch. Paths are pure
        // functions of their keys, so small shapes can span separate spawns.
        private const int MaxCachedReplayPaths = 256;
        private bool InReplayBatch => isInitializingVirtualInstanceValues || changeBatchDepth > 0;

        private void ReleaseReplayScratch()
        {
            replaySurfaceDeclarations = null;
            if (isDisposed || replayPathCount > MaxCachedReplayPaths)
            {
                replayChildPaths = null;
                replayPositions = null;
                replayPathCount = 0;
            }
            if (isDisposed)
            {
                spareReplayIndex?.Hash.Dispose();
                spareReplayIndex = null;
            }
        }

        private IEnumerable<byte> InitializeVirtualInstanceValuesCore(bool failClosed)
        {
            // Wrapper nodes retain the row object they were built from, and a
            // full rebuild mints new rows at the SAME deterministic ids. The
            // per-root dispose guard in ExpandVirtualInstanceRoot reads the
            // index that is about to be cleared, so it cannot see them:
            // snapshot the outgoing ids here and release their wrappers once
            // the new index is in place, or a held wrapper serves the old
            // expansion forever.
            var outgoingVirtualIds = new HashSet<string>(rowIndex.Count, StringComparer.Ordinal);
            foreach (HashSet<string> ids in virtualValueIdsByRoot.Values)
                outgoingVirtualIds.UnionWith(ids);
            InvalidateSharedEvaluationContext();
            if (Random.HasStoredInstances)
                foreach (var entry in rowIndex)
                    if (entry.Value.row != null)
                        ForgetRandomInstance(entry.Key, entry.Value.owner);
            immutableCopies.Clear();
            effectRescanPending |= instancesTracked;

            ClearVirtualValueNodes();
            foreach (var parents in virtualClassParentIdsByRoot.Values)
                foreach (var parent in parents)
                    InvalidateListenerOwner(parent.Value, parent.Key);
            if (attachedSaveClients.Count != 0)
                foreach (string id in virtualClassChildren.Keys)
                    ForgetAttachedChildLinks(id);
            virtualClassChildren.Clear();
            virtualPlacementsVersion++;
            virtualLookupBindingsByMember.Clear();
            membershipSnapshots.Clear();
            foreach (var save in attachedSaveClients)
                save.membershipSnapshots.Clear();
            virtualEntriesByContainer.Clear();
            virtualContainerByRow.Clear();
            virtualValueIdsByRoot.Clear();
            constantDeclarationValueIds.Clear();
            constantDeclarationRowIds.Clear();
            virtualClassParentIdsByRoot.Clear();
            foreach (string expansionId in NeoCollections.Snapshot(defaultListenerOwnersByExpansion.Keys))
                ClearListenerDefaults(expansionId);
            virtualClassChildIdsByRoot.Clear();
            footprintPins.Clear();
            virtualFootprintByRoot.Clear();
            identitySensitiveExpansionRoots.Clear();
            nestedReplayBoundaries.Clear();
            nestedReplayRootsByOwner.Clear();
            rootsAwaitingOwner.Clear();
            // A user client replays only User roots and reads only User rows;
            // a save client leaves User roots to its user client (P104 §4.3).
            MemberValue[] allRows = SnapshotVirtualRows(IsUserClient);
            var parentByValueId = new Dictionary<string, string>(allRows.Length, StringComparer.Ordinal);
            foreach (var step in BuildParentByValueIdSteps(allRows, parentByValueId))
                yield return step;
            var roots = OrderedReplayRoots(allRows, parentByValueId, filterByOwner: true);
            // Reserve one extra slot per replay root for its virtual defaults.
            // Counting only stored rows can put the next resize on the first
            // area transition, copying the whole index during play.
            if (roots.Count != 0 && !IsUserClient)
                rowIndex.EnsureCapacity(allRows.Length + roots.Count);
            partitionRowsAwaitingReplay = new List<MemberValue>();
            foreach (var step in ReplayRoots(roots, parentByValueId, failClosed))
                yield return step;
            // Grids those constructions loaded follow the roots that contain them.
            while (partitionRowsAwaitingReplay is { Count: > 0 } loadedRows)
            {
                partitionRowsAwaitingReplay = new List<MemberValue>();
                foreach (var step in ReplayPartitionRoots(WithRootsAwaitingOwner(loadedRows), failClosed))
                    yield return step;
            }
            partitionRowsAwaitingReplay = null;

            DisposeWrappersTouchingRows(outgoingVirtualIds);

            // The roots were created before replay so constructor and
            // variant code could resolve Assets/Save/Session/User. Rebind their
            // wrapper trees once the virtual child index is complete.
            foreach (var root in new[] { assets, save, session, user })
            {
                if (root == null)
                    continue;
                yield return 0;
                foreach (var child in RefreshClassChildren(root))
                {
                    yield return 0;
                    if (!child.isDisposed)
                        RefreshVirtualWrapperTree(child);
                }
            }
        }

        private IEnumerable<byte> ReplayRoots(
            List<(ObjectMemberValue root, bool variant, int depth)> roots,
            IReadOnlyDictionary<string, string> parentByValueId, bool failClosed)
        {
            var pendingRoots = new Dictionary<string, ObjectMemberValue>(StringComparer.Ordinal);
            var readyRoots = new Queue<ObjectMemberValue>(roots.Count);
            foreach (var item in roots)
            {
                yield return 0;
                // Saved content of an unloaded grid replays when the grid loads.
                if (AwaitsPartition(item.root))
                    continue;
                if (CanReplayVirtualInstanceRoot(item.root))
                    readyRoots.Enqueue(item.root);
                else
                    pendingRoots.Add(item.root.id, item.root);
            }
            // A saved row under a field its owner's constructor creates has no
            // stored link to that owner. The owner's replay exposes the field,
            // and with it every root stored below.
            var storedChildren = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var linked = new HashSet<string>(StringComparer.Ordinal);
            foreach (string rootId in pendingRoots.Keys)
            {
                string id = rootId;
                while (linked.Add(id) && parentByValueId.TryGetValue(id, out string? parentId))
                {
                    if (!storedChildren.TryGetValue(parentId, out var children))
                        storedChildren[parentId] = children = new List<string>();
                    children.Add(id);
                    id = parentId;
                }
            }
            var exposedIds = new Queue<string>();
            while (readyRoots.Count > 0)
            {
                yield return 0;
                ObjectMemberValue root = readyRoots.Dequeue();
                if (!HasReplayedVirtualRoot(root))
                    ExpandVirtualInstanceRootOrReport(root, failClosed);
                if (pendingRoots.Count == 0 || !virtualClassChildIdsByRoot.TryGetValue(
                        root.id,
                        out HashSet<string>? classChildIds))
                {
                    continue;
                }
                foreach (string classChildId in classChildIds)
                {
                    exposedIds.Enqueue(classChildId);
                    while (exposedIds.Count > 0)
                    {
                        string id = exposedIds.Dequeue();
                        if (pendingRoots.Remove(id, out ObjectMemberValue? nestedRoot))
                            readyRoots.Enqueue(nestedRoot);
                        if (storedChildren.Remove(id, out var children))
                            foreach (string childId in children)
                                exposedIds.Enqueue(childId);
                    }
                }
            }
            // Unreferenced authored rows are not part of a runtime graph.
            // Exports can retain detached historical children; do not execute
            // their constructors. Persisted save roots still fail closed,
            // unless the object that owns them can still load.
            var unresolvedOwners = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (ObjectMemberValue root in pendingRoots.Values)
            {
                yield return 0;
                if (!PersistedData.values.TryGetValue(root.id, out MemberValue? saved)
                    || saved is not ObjectMemberValue currentRoot)
                    continue;
                if (OwnersCanLoad && HasUnresolvedOwner(root.id, parentByValueId, unresolvedOwners))
                    rootsAwaitingOwner.Add(root.id);
                else if (IsVirtualInstanceRoot(currentRoot))
                    ExpandVirtualInstanceRootOrReport(currentRoot, failClosed);
            }
        }

        // Saved roots a replay reached before the object that owns them. Each
        // later partition load offers them again.
        private readonly HashSet<string> rootsAwaitingOwner = new(StringComparer.Ordinal);

        /// <summary>
        /// Whether a grid's rows have yet to replay, which can construct the
        /// owner of a saved row. A user client loads no grids.
        /// </summary>
        private bool OwnersCanLoad =>
            !IsUserClient && (!AllPartitionsLoaded || partitionRowsAwaitingReplay is { Count: > 0 });

        /// <summary>
        /// Whether a stored row hangs off a constructed field that no replayed
        /// object has. Only the replay of the field's owner can tell whose it
        /// is. <paramref name="known"/> keeps the answer for each row above it.
        /// </summary>
        private bool HasUnresolvedOwner(
            string valueId, IReadOnlyDictionary<string, string> parentByValueId, Dictionary<string, bool> known)
        {
            var path = new List<string>();
            string id = valueId;
            bool unresolved;
            while (!known.TryGetValue(id, out unresolved))
            {
                // Rows that store each other have no owner.
                known[id] = false;
                path.Add(id);
                if (parentByValueId.TryGetValue(id, out string? parentId))
                {
                    id = parentId;
                    continue;
                }
                unresolved = IsDerivedValueId(id)
                    && !data.values.ContainsKey(id)
                    && !TryCommittedPlacement(id, out _)
                    && !TryFootprintRoot(id, out _);
                break;
            }
            foreach (string pathId in path)
                known[pathId] = unresolved;
            return unresolved;
        }

        private MemberValue[] SnapshotVirtualRows(bool userOnly) =>
            SnapshotVirtualRows(data.values, PersistedData.values.Values, sessionData.values.Values,
                userOnly ? new List<MemberValue>(AuthoredUserRows()) : null);

        internal static MemberValue[] SnapshotVirtualRows(
            Dictionary<string, MemberValue> authored,
            Dictionary<string, MemberValue>.ValueCollection saved,
            Dictionary<string, MemberValue>.ValueCollection session,
            List<MemberValue>? userRows = null)
        {
            int sourceCount = userRows?.Count ?? authored.Count;
            int overlayCount = saved.Count + session.Count;
            var rows = new MemberValue[sourceCount + overlayCount];
            saved.CopyTo(rows, sourceCount);
            session.CopyTo(rows, sourceCount + saved.Count);

            // A keyed authored store is already unique. Only ids that occur
            // in an overlay need a position for a later row to replace.
            // With as many changes as authored rows, grouping everything
            // directly avoids an extra pass over the larger set.
            bool sparse = userRows == null && overlayCount < sourceCount;
            var positions = new Dictionary<string, int>(sparse ? overlayCount : rows.Length, StringComparer.Ordinal);
            int count = 0;
            if (sparse)
            {
                // For small overlays, matching the few shadowed rows by
                // reference avoids hashing every authored id. Above about
                // 6% the extra authored lookups cost more than they save.
                var overrides = overlayCount > 0 && overlayCount <= sourceCount / 16
                    ? new HashSet<MemberValue>(NeoReferenceEqualityComparer.Instance) : null;
                for (int i = sourceCount; i < rows.Length; i++)
                {
                    if (rows[i].id is not { } id)
                        continue;
                    if (overrides == null)
                        positions[id] = -1;
                    else if (authored.TryGetValue(id, out var original) && original.id == id)
                        overrides.Add(original);
                }
                foreach (var pair in authored)
                {
                    if (pair.Key != pair.Value.id)
                    {
                        // Malformed ids can repeat even within the authored store.
                        authored.Values.CopyTo(rows, 0);
                        positions.Clear();
                        count = 0;
                        break;
                    }
                    if (overrides != null
                        ? overrides.Count != 0 && overrides.Remove(pair.Value)
                        : overlayCount != 0 && positions.ContainsKey(pair.Key))
                        positions[pair.Key] = count;
                    rows[count++] = pair.Value;
                }
            }
            else if (userRows != null)
                userRows.CopyTo(rows, 0);
            else
                authored.Values.CopyTo(rows, 0);

            // Keep the first position and the last row, including for a null id.
            int nullPosition = -1;
            for (int i = count; i < rows.Length; i++)
            {
                MemberValue row = rows[i];
                if (row.id is null)
                {
                    if (nullPosition < 0)
                        nullPosition = count++;
                    rows[nullPosition] = row;
                }
                else if (positions.TryGetValue(row.id, out int position) && position >= 0)
                    rows[position] = row;
                else
                {
                    positions[row.id] = count;
                    rows[count++] = row;
                }
            }
            if (count != rows.Length)
                Array.Resize(ref rows, count);
            return rows;
        }

        /// <summary>The authored rows of the User subtree, as the authored-ownership walk classified them.</summary>
        private IEnumerable<MemberValue> AuthoredUserRows()
        {
            foreach (var pair in authoredOwnership)
                if (pair.Value == NeoValueOwnership.User && data.values.TryGetValue(pair.Key, out var row))
                    yield return row;
        }

        /// <summary>Whether this client replays <paramref name="root"/>: User roots replay only in a user client.</summary>
        private bool ReplaysVirtualRootHere(ObjectMemberValue root)
        {
            bool user = userData.values.ContainsKey(root.id)
                || authoredOwnership.TryGetValue(root.id, out NeoValueOwnership ownership) && ownership == NeoValueOwnership.User;
            return user == IsUserClient;
        }

        private bool CanReplayVirtualInstanceRoot(ObjectMemberValue root)
        {
            return sessionData.values.ContainsKey(root.id)
                || TryInferClassPlacement(root, out _);
        }

        /// <summary>
        /// The Class placement a stored root replays under: its slot, or the
        /// held class of an <c>object</c> slot's class row, as it stores
        /// (P127 §1.3).
        /// </summary>
        private bool TryInferClassPlacement(
            ObjectMemberValue root,
            [NotNullWhen(true)] out ClassMember? placement)
        {
            placement = TryInferMemberForValueId(root.id, out Member? member)
                ? ExpansionPayloadMember(root, member) as ClassMember
                : null;
            return placement is not null;
        }

        /// <summary>
        /// True for an unstamped row with no expansion that stores every
        /// field of its class: it omits nothing, so no default replays.
        /// </summary>
        private bool StoresEveryField(ObjectMemberValue root)
        {
            if (IsVirtualInstanceRoot(root) || virtualFootprintByRoot.ContainsKey(root.id))
                return false;
            foreach (MergedSchemaEntry entry in ResolveInstanceSurfaceSchema(root.classId!))
            {
                if (!root.value!.ContainsKey(entry.schemaKey))
                    return false;
            }
            return true;
        }

        /// <summary>Whether a root is a materialized spine, which the root that owns it overlays.</summary>
        private bool IsOverlaidSpine(ObjectMemberValue root) =>
            TryFootprintRoot(root.id, out string? spineOwner) && spineOwner != root.id;

        private static bool IsStoredClassDefaultRoot(ObjectMemberValue root) =>
            IsVirtualInstanceRoot(root) || (root.classId is not null && root.constructorArgs is null && root.HasPayload);

        /// <summary>
        /// Expands one root, scoping any failure to that root. A malformed
        /// root must not gut the whole index: the live path keeps every other
        /// root's virtual values and surfaces the failure, mirroring how a
        /// partition load replays only its own placement roots.
        /// </summary>
        /// <param name="placement">The root's placement, when the caller just inferred it.</param>
        private void ExpandVirtualInstanceRootOrReport(
            ObjectMemberValue root,
            bool failClosed,
            ClassMember? placement = null)
        {
            try
            {
                if (IsVirtualInstanceRoot(root) && IsOverlaidSpine(root))
                    return;
                // Nothing between here and the replay moves the root, so its
                // placement is inferred once.
                if (!IsVirtualInstanceRoot(root))
                {
                    if (IsAuthoredPartialValue(root.id) || StoresEveryField(root))
                        return;
                    if ((virtualClassChildren.ContainsKey(root.id)
                            && TryFootprintRoot(root.id, out string? owner) && owner != root.id)
                        || (placement is null && !TryInferClassPlacement(root, out placement))
                        || placement.Payload == NeoMemberPayloadKind.Partial)
                        return;
                }
                if (!sessionData.values.ContainsKey(root.id))
                {
                    if (placement is null)
                        TryInferClassPlacement(root, out placement);
                    AssertPersistedVirtualInstanceRootIsClassPlacement(root, placement);
                }
                ExpandVirtualInstanceRoot(root, placement);
            }
            catch (Exception error) when (neededPartition is null)
            {
                ClearVirtualInstanceRoot(root.id);
                // A stamped root's recipe is durable creation data, so a load
                // fails closed on it. An unstamped row only projects
                // declaration defaults onto the fields it omits: when they
                // cannot be evaluated, report the row and keep loading.
                if (failClosed && !IsVirtualInstanceRoot(root) && error is not NeoSaveValueRefusedException)
                {
                    ReportUnavailableOmittedDefaults(root, error);
                    return;
                }
                if (failClosed)
                    throw;
                Debug.LogWarning(
                    $"[NeoCompose] P75 could not replay instance root '{root.id}' of class '{root.classId}' from the incoming live content; its virtual values are unavailable until the next successful apply. {error}");
            }
        }

        private static void ReportUnavailableOmittedDefaults(ObjectMemberValue root, Exception error) =>
            Debug.LogError(
                $"[NeoCompose] Stored row '{root.id}' of class '{root.classId}' could not evaluate the defaults of the fields it omits, so those fields are unavailable. {error.Message}");

        private void AssertPersistedVirtualInstanceRootIsClassPlacement(
            ObjectMemberValue root,
            ClassMember? placement)
        {
            if (placement is null)
            {
                throw new InvalidOperationException(
                    $"P75 sparse instance root '{root.id}' is not reachable through a Class member placement.");
            }
            if (string.IsNullOrEmpty(root.classId))
            {
                throw new InvalidOperationException(
                    $"P75 sparse instance root '{root.id}' has no resolvable Class type.");
            }
            if (!data.classes.ContainsKey(root.classId))
            {
                throw new InvalidOperationException(
                    $"P75 sparse instance root '{root.id}' references missing class '{root.classId}'.");
            }
        }

        /// <summary>
        /// P75 §6 — records the variant <c>ToVariant</c> applied as the root's
        /// applied layer. The imperative Apply closure has already run; the
        /// layer's declarative halves stay virtual and are replayed here after
        /// their answered pins clear. Base retires the applied layer and never
        /// touches the variant that built the root.
        /// </summary>
        /// <returns>False when the root already resolves through this variant.</returns>
        internal bool StampVirtualInstanceVariant(
            NeoMemberClassWritable node,
            NeoValueOwnership ownership,
            string? variantId,
            string? rowValueId)
        {
            string valueId = node.value?.id
                ?? throw new InvalidOperationException(
                    "ToVariant receiver has no backing value row.");
            if (TryGetOverlaidValue(
                    ownership,
                    valueId,
                    out ObjectMemberValue? current)
                && ResolvesThroughVariant(current, variantId, rowValueId))
            {
                return false;
            }
            if (ownership == NeoValueOwnership.Asset)
            {
                throw new InvalidOperationException(
                    "ToVariant cannot change an immutable asset instance.");
            }
            if (!TryGetOverlaidValue(
                    ownership,
                    valueId,
                    out ObjectMemberValue? source))
            {
                throw new InvalidOperationException(
                    $"ToVariant could not shadow instance root '{valueId}'.");
            }
            var root = (ObjectMemberValue)CloneRowForWrite(source);
            root.instanceAppliedVariantId = variantId;
            root.instanceAppliedVariantRowValueId = rowValueId;
            // The applied layer is no eligibility marker of its own. A row
            // with no construction recipe gains the implicit pair, so it
            // expands and the layer replays over its own construction.
            StampConstructionProvenance(
                root,
                root.hasInstanceConstructorId ? root.instanceConstructorId : null,
                root.constructorArgs ?? new Dictionary<string, JToken?>());
            SetWritableValue(ownership, root, "instanceAppliedVariantId");
            if (IsPreparingVariant && !isReplayingVirtualInstance)
                RefreshPreparedVariant(node, root);
            else
                RefreshVirtualWrapperTree(node);
            return true;
        }

        /// <summary>
        /// Whether <paramref name="root"/> already resolves through the
        /// selection: its applied layer when it has one, otherwise the
        /// variant that built it. Base matches a root with no applied layer.
        /// </summary>
        private static bool ResolvesThroughVariant(
            ObjectMemberValue root,
            string? variantId,
            string? rowValueId)
        {
            if (root.instanceAppliedVariantId is not null)
            {
                return root.instanceAppliedVariantId == variantId
                    && root.instanceAppliedVariantRowValueId == rowValueId;
            }
            if (variantId is null)
                return true;
            return root.instanceVariantId == variantId
                && root.instanceVariantRowValueId == rowValueId;
        }

        /// <summary>
        /// A variant's new instance as its root's first expansion. The
        /// construction runs once, inside that expansion, and its snapshot is
        /// what a spawn or the first <c>ToVariant</c> restores.
        /// </summary>
        internal ObjectMemberValue AddVariantInstanceRoot(string classId, VariantRecord? record, string? lookupRowValueId)
        {
            NeoTimestamp now = NeoTimestamp.Now();
            var root = new ObjectMemberValue
            {
                id = Guid.NewGuid().ToString(),
                createdAt = now,
                updatedAt = now,
                classId = classId,
                value = new Dictionary<string, string>(),
                instanceVariantId = record?.id,
                instanceVariantRowValueId = lookupRowValueId,
                // The variant's closed target (P127 §4.9).
                genericBindings = record?.typeArguments is { Count: > 0 } arguments
                    ? new Dictionary<string, TypeBinding>(arguments, StringComparer.Ordinal)
                    : null,
            };
            bool reusable = record != null && lookupRowValueId == null && root.genericBindings == null;
            // A new constructor can read arbitrary script state. An existing
            // recipe has already proved that its inputs are immutable assets.
            ConstructionSnapshot? recipe = reusable && HasPendingScriptWrites && ReadsWithoutCapture
                && CanInstallScriptAllocation && !HoldsScriptAliases
                && scriptWriteBatch is { ChangesOwnership: false }
                ? RepeatedVariant(root) : null;
            if (recipe == null)
                CommitScriptWrites();
            if (record is null)
                StampConstructionProvenance(root, null, new Dictionary<string, JToken?>());
            try
            {
                CommitVariantRoot(root, reusable, recipe);
            }
            // The recipe's own error, as when Initialize() ran it outside a replay.
            catch (InvalidOperationException error) when (error.Data[ReplayRootKey] as string == root.id && error.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(error.InnerException).Throw();
                throw;
            }
            return sessionData.values.TryGetValue(root.id, out var installed) && installed is ObjectMemberValue instance
                ? instance : throw new InvalidOperationException("Variant initialization did not install its root.");
        }

        private void CommitVariantRoot(ObjectMemberValue root, bool reusable, ConstructionSnapshot? recipe)
        {
            using var immediate = new NeoWritePlan.Immediate(this);
            var plan = immediate.Plan;
            plan.Set(NeoValueOwnership.Session, root, silent: true);
            plan.NewVariant = reusable ? root : null;
            plan.VariantRecipe = recipe;
            plan.Commit();
        }

        // Names the root on the error its failed replay throws.
        private const string ReplayRootKey = "NeoReplayRootId";

        internal void RefreshVirtualInstanceVariant(
            NeoMemberClassWritable node,
            NeoValueOwnership ownership)
        {
            string valueId = node.value?.id
                ?? throw new InvalidOperationException(
                    "ToVariant receiver has no backing value row.");
            if (!TryGetOverlaidValue(
                    ownership,
                    valueId,
                    out ObjectMemberValue? root))
            {
                throw new InvalidOperationException(
                    $"ToVariant could not refresh instance root '{valueId}'.");
            }
            if (IsPreparingVariant && !isReplayingVirtualInstance)
                RefreshPreparedVariant(node, root);
            else
            {
                ExpandVirtualInstanceRoot(root);
                RefreshVirtualWrapperTree(node);
            }
        }

        /// <summary>
        /// Child value id -> the id of the row that owns it, over whichever
        /// corpus is supplied: class/dictionary bodies, constructor-settled
        /// aggregate arguments, ordered-list bodies, and unordered-list
        /// containment stamps.
        /// </summary>
        private Dictionary<string, string> BuildParentByValueId(MemberValue[] rows)
        {
            var parentByValueId = new Dictionary<string, string>(rows.Length, StringComparer.Ordinal);
            foreach (var step in BuildParentByValueIdSteps(rows, parentByValueId))
            {
            }
            return parentByValueId;
        }

        private IEnumerable<byte> BuildParentByValueIdSteps(
            MemberValue[] snapshot, Dictionary<string, string> parentByValueId)
        {
            // Size the temporary index to the arrays in this snapshot. Growing
            // it through each capacity allocates several copies on every load.
            int arrayCount = 0;
            foreach (MemberValue row in snapshot)
                if (row is ArrayMemberValue)
                    arrayCount++;
            var arrayById = new Dictionary<string, int>(arrayCount, StringComparer.Ordinal);
            var arrays = new (ArrayMemberValue row, bool classified, bool? lookup)[arrayCount];
            int index = 0;
            // Object and explicit container edges identify the owning graph
            // without schema inference. Establish those first so an array only
            // needs its member type when one of its entries already has a
            // stronger parent. That collision is the only place List ownership
            // and Lookup reference semantics differ for replay ordering.
            foreach (MemberValue row in snapshot)
            {
                yield return 0;
                if (row is ObjectMemberValue objectRow)
                {
                    if (objectRow.value is not null)
                    {
                        if (objectRow.classId is null && objectRow.value.Count > 0
                            && TryInferMemberForValueId(row.id, out Member? member)
                            && TryResolveDictionaryKeyMember(member, row) is not null)
                            foreach (string keyId in objectRow.value.Keys)
                                parentByValueId.TryAdd(keyId, row.id);
                        foreach (string childId in objectRow.value.Values)
                            if (childId is not null)
                                parentByValueId.TryAdd(childId, row.id);
                    }

                    if (SettledAggregateConstructor(objectRow) is { } constructor)
                    {
                        foreach (var parameter in SettledAggregateParameters(constructor))
                            if (TryGetSettledAggregateLink(objectRow, null, false, parameter, out var childId, out _))
                                parentByValueId.TryAdd(childId, row.id);
                    }
                }
                else if (row is ArrayMemberValue array)
                {
                    arrayById.TryAdd(array.id, index);
                    arrays[index++].row = array;
                }
                if (row.containerId is not null)
                    parentByValueId.TryAdd(row.id, row.containerId);
            }
            // Walk the arrays in snapshot order. A conflict can classify
            // either participant, including one we haven't reached yet.
            for (int current = 0; current < arrays.Length; current++)
            {
                yield return 0;
                var arrayRow = arrays[current].row;
                if (arrayRow.value is null || arrays[current].lookup == true)
                    continue;
                foreach (string childId in arrayRow.value)
                {
                    if (childId is null)
                        continue;
                    if (parentByValueId.TryAdd(childId, arrayRow.id))
                        continue;
                    if (!parentByValueId.TryGetValue(
                            childId,
                            out string? priorParentId)
                        || priorParentId == arrayRow.id)
                    {
                        continue;
                    }
                    bool? currentLookup = IsLookup(current);
                    bool priorLookup = arrayById.TryGetValue(priorParentId, out int prior) && IsLookup(prior) == true;
                    if (priorLookup)
                        RemoveTentativeEdges(arrays[prior].row);
                    if (currentLookup == true)
                    {
                        RemoveTentativeEdges(arrayRow);
                        break;
                    }
                    if (priorLookup && currentLookup == false)
                        parentByValueId[childId] = arrayRow.id;
                }
            }

            bool? IsLookup(int slot)
            {
                ref var entry = ref arrays[slot];
                if (!entry.classified)
                {
                    entry.lookup = TryInferMemberForValueId(entry.row.id, out Member? member)
                        ? member is LookupMember : null;
                    entry.classified = true;
                }
                return entry.lookup;
            }

            void RemoveTentativeEdges(ArrayMemberValue array)
            {
                foreach (string valueId in array.value ?? Array.Empty<string>())
                {
                    if (valueId is not null
                        && parentByValueId.TryGetValue(
                            valueId,
                            out string? parentId)
                        && parentId == array.id)
                    {
                        parentByValueId.Remove(valueId);
                    }
                }
            }
        }

        private int AuthoredContainmentDepth(
            string valueId,
            IReadOnlyDictionary<string, string> parentByValueId)
        {
            // A short chain that ends cannot contain a cycle. Restart
            // longer walks with the original cycle guard and depth rule.
            int depth = 0;
            string cursor = valueId;
            while (depth < 8)
            {
                if (!parentByValueId.TryGetValue(cursor, out string? parent))
                    return depth;
                cursor = parent;
                depth++;
            }
            depth = 0;
            cursor = valueId;
            var seen = RentIdSet();
            while (seen.Add(cursor)
                && parentByValueId.TryGetValue(cursor, out string? parentId))
            {
                depth++;
                cursor = parentId;
            }
            ReturnIdSet(seen);
            return depth;
        }

        private List<(ObjectMemberValue root, bool variant, int depth)> OrderedReplayRoots(
            IEnumerable<MemberValue> rows, Dictionary<string, string> parentByValueId, bool filterByOwner)
        {
            var roots = new List<(ObjectMemberValue root, bool variant, int depth)>();
            foreach (MemberValue row in rows)
            {
                if (row is ObjectMemberValue { classId: not null } root
                    && IsStoredClassDefaultRoot(root) && (!filterByOwner || ReplaysVirtualRootHere(root)))
                    roots.Add((root, VariantGraphs.ContainsKey(root.id), AuthoredContainmentDepth(root.id, parentByValueId)));
            }
            // A nested root must overwrite the provisional placement its
            // containing replay installs. Both input snapshots have unique ids.
            roots.Sort((a, b) =>
            {
                if (a.variant != b.variant)
                    return a.variant ? -1 : 1;
                return a.depth != b.depth
                    ? a.depth.CompareTo(b.depth)
                    : string.CompareOrdinal(a.root.id, b.root.id);
            });

            return roots;
        }

        /// <summary>
        /// The rows whose roots replay when a partition loads: its authored
        /// rows, and the save's rows in it, which waited for it. A save's copy
        /// of an authored row stands for that row, in the partition the save
        /// moved it to.
        /// </summary>
        private IReadOnlyCollection<MemberValue> PartitionReplayRows(
            string mapKey, IReadOnlyDictionary<string, MemberValue> authoredRows)
        {
            var rows = new Dictionary<string, MemberValue>(authoredRows, StringComparer.Ordinal);
            foreach (var saved in PersistedData.values)
                if (saved.Value.mapKey == mapKey || string.IsNullOrEmpty(saved.Value.mapKey) && rows.ContainsKey(saved.Key))
                    rows[saved.Key] = saved.Value;
                else
                    rows.Remove(saved.Key);
            return rows.Values;
        }

        private IReadOnlyCollection<MemberValue> WithRootsAwaitingOwner(IReadOnlyCollection<MemberValue> loadedRows)
        {
            if (rootsAwaitingOwner.Count == 0)
                return loadedRows;
            var rows = new Dictionary<string, MemberValue>(loadedRows.Count + rootsAwaitingOwner.Count, StringComparer.Ordinal);
            foreach (MemberValue row in loadedRows)
                rows[row.id] = row;
            foreach (string id in rootsAwaitingOwner)
                if (PersistedData.values.TryGetValue(id, out MemberValue? saved)
                    && saved is ObjectMemberValue root && !HasReplayedVirtualRoot(root))
                    rows[id] = root;
            return rows.Values;
        }

        private void InitializeVirtualInstanceValuesForLoadedRows(IEnumerable<MemberValue> loadedRows)
        {
            bool outermost = !isInitializingVirtualInstanceValues;
            isInitializingVirtualInstanceValues = true;
            try
            {
                foreach (var step in ReplayPartitionRoots(loadedRows, failClosed: true))
                {
                }
            }
            finally
            {
                if (outermost)
                    FinishVirtualReplay();
            }
        }

        // Only this partition's roots are replayed, but their DEPTH has to
        // be measured against the whole corpus: a partition root nested
        // under a main-map parent has no parent inside the partition and
        // would sort to depth 0, replaying before the outer root whose
        // scope must lose to it.
        private IEnumerable<byte> ReplayPartitionRoots(IEnumerable<MemberValue> loadedRows, bool failClosed)
        {
            var parentByValueId = BuildParentByValueId(SnapshotVirtualRows(userOnly: false));
            return ReplayRoots(OrderedReplayRoots(loadedRows, parentByValueId, filterByOwner: false), parentByValueId, failClosed);
        }

        private IReadOnlyCollection<string> ClearVirtualInstanceValuesForRows(
            IEnumerable<MemberValue> rows)
        {
            var removedVirtualIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (MemberValue row in rows)
            {
                if (row is not ObjectMemberValue root
                    || !IsStoredClassDefaultRoot(root))
                {
                    continue;
                }
                if (virtualValueIdsByRoot.TryGetValue(
                        root.id,
                        out HashSet<string>? valueIds))
                {
                    removedVirtualIds.UnionWith(valueIds);
                }
                ClearVirtualInstanceRoot(root.id);
            }
            return removedVirtualIds;
        }

        private static NeoMember[] RefreshClassChildren(NeoMemberClass node)
        {
            // Only wrappers retained from before the refresh can be stale.
            var children = NeoCollections.Snapshot(node.BoundChildren);
            node.RefreshChildrenAfterConstruction();
            return children;
        }

        private static void RefreshVirtualWrapperTree(NeoMember node)
        {
            switch (node)
            {
                case NeoMemberClass classNode:
                    foreach (NeoMember child in RefreshClassChildren(classNode))
                        if (!child.isDisposed)
                            RefreshVirtualWrapperTree(child);
                    break;
                case NeoMemberList listNode:
                    foreach (NeoMember child in new List<NeoMember>(listNode))
                        RefreshVirtualWrapperTree(child);
                    break;
                case NeoMemberDictionary dictionaryNode:
                    var children = new List<NeoMember>();
                    foreach (var pair in dictionaryNode)
                        children.Add(pair.Value);
                    foreach (NeoMember child in children)
                        RefreshVirtualWrapperTree(child);
                    break;
            }
        }

        /// <param name="placement">The root's placement when the caller has just inferred it.</param>
        private void ExpandVirtualInstanceRoot(ObjectMemberValue instanceRoot, ClassMember? placement = null)
        {
            bool repeats = VerifiesReplayShortcuts && StillHoldsReplay(instanceRoot);
            PreparedVirtualExpansion? held = repeats ? replayedEmptyRoots[instanceRoot.id] : null;
            PreparedVirtualExpansion expansion = ConstructRestarting(instanceRoot, prepareOnly: false, placement);
            if (isInitializingVirtualInstanceValues)
            {
                bool placesOnly = InstallsOnlyPlacements(expansion);
                if (held is not null && (!placesOnly || !StillHolds(held)))
                {
                    throw new InvalidOperationException(
                        $"P130 root '{instanceRoot.id}' installed different state when this load replayed it again.");
                }
                if (placesOnly)
                    replayedEmptyRoots[instanceRoot.id] = expansion;
                else
                    RecycleExpansion(expansion);
            }
            // Effects its constructors' writes queued run once no replay encloses them.
            DrainDeferredEffects();
        }

        // While set, a construction that needs an unloaded partition stops
        // and names it here, for its outermost caller to load and start over.
        private bool constructionRestarts;
        private string? neededPartition;

        /// <summary>
        /// Constructs one root. Loading a grid replays its objects, which can
        /// be what this construction is reading, or can read this root. So a
        /// grid never loads midway: the construction stops, the grid loads
        /// against the settled graph, and the construction starts over. Each
        /// restart loads one more grid.
        /// </summary>
        private PreparedVirtualExpansion ConstructRestarting(ObjectMemberValue root, bool prepareOnly, ClassMember? placement = null)
        {
            // An enclosing construction starts over as a whole.
            if (constructionRestarts || AllPartitionsLoaded)
                return Construct();
            while (true)
            {
                constructionRestarts = true;
                try
                {
                    var expansion = Construct();
                    if (neededPartition is null)
                        return expansion;
                }
                catch (Exception) when (neededPartition is not null)
                {
                }
                finally { constructionRestarts = false; }
                LoadNeededPartition();
            }

            PreparedVirtualExpansion Construct()
            {
                replayingVirtualRootIds.Enter(this, root);
                try
                {
                    return ExpandVirtualInstanceRootCore(root, prepareOnly, placement: placement);
                }
                finally { replayingVirtualRootIds.Remove(root.id); }
            }
        }

        /// <summary>Stops a construction. NeoScript can't catch it, and doesn't report it.</summary>
        internal sealed class NeoConstructionRestart : Exception
        {
            internal NeoConstructionRestart(string mapKey)
                : base($"This construction starts over once value partition '{mapKey}' loads.")
            {
            }
        }

        private void LoadNeededPartition()
        {
            string mapKey = neededPartition!;
            neededPartition = null;
            LoadValuePartition(mapKey);
        }

        /// <summary>Reads a row a construction was given, from the grid that holds it.</summary>
        private bool TryReadReplayArgument(string valueId, [NotNullWhen(true)] out MemberValue? row)
        {
            if (!AllPartitionsLoaded && TryGetValue(valueId, out row))
                LoadReferencedPartition(valueId, row);
            EnsureVirtualReplayArgumentReady(valueId);
            if (TryGetValue(valueId, out row))
                return true;
            return LoadReferencedPartition(valueId, null) && TryReadReplayArgument(valueId, out row);
        }

        private void EnsureVirtualReplayArgumentReady(string valueId)
        {
            if (!virtualInstanceReplayReady || !isReplayingVirtualInstance
                || valueId == replayingVirtualInstanceRootId)
                return;
            if (candidateReplay is not null)
            {
                if (candidateReplay.AffectedRoots.Contains(valueId))
                    PrepareCandidateRoot(valueId);
                return;
            }
            if ((data.values.ContainsKey(valueId) || PersistedData.values.ContainsKey(valueId))
                && ResolveValueRow(valueId) is ObjectMemberValue root
                && IsStoredClassDefaultRoot(root)
                && !HasReplayedVirtualRoot(root)
                && !StoresEveryField(root)
                // The expansion refuses these roots wherever they are placed,
                // so ask before inferring a placement.
                && !(IsVirtualInstanceRoot(root) ? IsOverlaidSpine(root) : IsAuthoredPartialValue(root.id)))
            {
                ClassMember? placement = null;
                if (sessionData.values.ContainsKey(root.id) || TryInferClassPlacement(root, out placement))
                    ExpandVirtualInstanceRootOrReport(root, failClosed: true, placement);
            }
        }

#if NEO_COMPOSE_PROFILING
        private static readonly Unity.Profiling.ProfilerMarker ReplayRootMarker = new("NeoCompose.Replay.Root");
        private static readonly Unity.Profiling.ProfilerMarker ReplayConstructMarker = new("NeoCompose.Replay.Construct");
        private static readonly Unity.Profiling.ProfilerMarker ReplayIndexMarker = new("NeoCompose.Replay.Index");
        private static readonly Unity.Profiling.ProfilerMarker ReplayOverlayMarker = new("NeoCompose.Replay.Overlay");
        private static readonly Unity.Profiling.ProfilerMarker ReplayCleanupMarker = new("NeoCompose.Replay.Cleanup");
#endif

        // Only an idle index can be reused. A nested replay claims its own.
        private ReplayIndex? spareReplayIndex;

        private sealed class ReplayIndex : IDisposable
        {
            private readonly NeoClient client;
            internal readonly SHA1 Hash = SHA1.Create();
            internal readonly Dictionary<string, string> Ids = new(StringComparer.Ordinal);
            internal readonly Dictionary<MemberValue, IReadOnlyDictionary<string, NeoGenericEnvEntry>> Environments = new();
            internal readonly Stack<VirtualExpansionNode> Pending = new();
            internal bool Indexed;
            internal readonly Dictionary<(string scopeId, string identity), string> PreviousIds = new();

            // Only an unchanged scope and source identity reproduce the
            // same UUID. A materialized override has no such identity.
            internal void ReuseIds(string rootId, string namespaceId)
            {
                if (!client.virtualClassChildIdsByRoot.TryGetValue(rootId, out var children))
                    return;
                foreach (string id in children)
                    if (client.TryCommittedPlacement(id, out var placement)
                        && placement.identityScope is { } scope && scope.Root.Id == namespaceId
                        && placement.identity is { } identity)
                        PreviousIds[(scope.Id, identity)] = id;
            }
            private readonly List<VirtualExpansionNode> nodes = new();
            private int used;

            // The graph is local to this replay. Installation keeps the rows,
            // placements and links themselves, never their traversal nodes.
            internal VirtualExpansionNode NextNode()
            {
                if (used == nodes.Count)
                    nodes.Add(new VirtualExpansionNode());
                return nodes[used++];
            }

            internal ReplayIndex(NeoClient client) => this.client = client;

            public void Dispose()
            {
                // Clear walks every bucket, so an index a large graph grew is
                // dropped: EnsureCapacity(0) reads the capacity without growing it.
                if (!client.InReplayBatch && client.replayPathCount > MaxCachedReplayPaths)
                    client.ReleaseReplayScratch();
                if (!Indexed || client.isDisposed || client.spareReplayIndex is not null
                    || used > 128 || PreviousIds.Count > 128 || Ids.EnsureCapacity(0) > 128 || Environments.Count > 64)
                {
                    Hash.Dispose();
                    return;
                }
                Indexed = false;
                PreviousIds.Clear();
                Ids.Clear();
                Environments.Clear();
                Pending.Clear();
                while (used > 0)
                    nodes[--used].Reset();
                client.spareReplayIndex = this;
            }
        }

        private ReplayAllocationScope? replayAllocationScope;

        private void RecordReplayAllocation(string id)
        {
            for (var scope = replayAllocationScope; scope is not null; scope = scope.Parent)
                scope.Ids.Add(id);
        }

        internal void RememberReplayEntryOrder(List<string> ids)
        {
            if (replayAllocationScope is not { } scope || ids.Count < 2)
                return;
            var order = scope.UnorderedEntryOrder ??= new(StringComparer.Ordinal);
            for (int i = 0; i < ids.Count; i++)
                order.TryAdd(ids[i], order.Count);
        }

        // Temporary rows belong to a replay, not to the whole Session store.
        // Nested scopes include their allocations in the enclosing scope so an
        // initializer failure also reclaims rows created before the failure.
        private sealed class ReplayAllocationScope : IDisposable, IComparer<string>
        {
            private readonly NeoClient client;
            internal readonly ReplayAllocationScope? Parent;
            internal readonly HashSet<string> Ids;
            internal readonly List<NeoMember> Nodes = new();
            internal Dictionary<string, int>? UnorderedEntryOrder;
            // Constructor position determines an entry's replay path when it has no
            // authored source id. Its freshly allocated UUID cannot order that path.
            int IComparer<string>.Compare(string? a, string? b)
            {
                if (a is null || b is null)
                    return StringComparer.Ordinal.Compare(a, b);
                var order = UnorderedEntryOrder!;
                int byPosition = order.GetValueOrDefault(a, int.MaxValue)
                    .CompareTo(order.GetValueOrDefault(b, int.MaxValue));
                return byPosition != 0 ? byPosition : StringComparer.Ordinal.Compare(a, b);
            }

            internal NeoChangeListenerMap? ExistingListenerDefaults;
            internal List<DefaultListenerProjection>? ExistingListenerProjections;
            internal NeoChangeListenerMap ListenerDefaults => ExistingListenerDefaults ??= new();
            internal List<DefaultListenerProjection> ListenerProjections => ExistingListenerProjections ??= new();

            internal ReplayAllocationScope(NeoClient client)
            {
                this.client = client;
                Parent = client.replayAllocationScope;
                Ids = client.RentIdSet();
                client.replayAllocationScope = this;
            }

            public void Dispose()
            {
#if NEO_COMPOSE_PROFILING
                using var marker = ReplayCleanupMarker.Auto();
#endif
                client.replayAllocationScope = Parent;
                // Retire wrappers before removing rows so no listener can read
                // a partially reclaimed constructor graph.
                foreach (NeoMember node in Nodes)
                    if (!node.isDisposed && (node.overrideValueId ?? node.value?.id) is string id && Ids.Contains(id))
                        node.Dispose();
                if (client.candidateReplay is not null)
                {
                    foreach (string id in Ids)
                        client.candidateReplay.SetAllocation(id, null);
                }
                // During loading these fresh Session ids are private to the
                // constructor. Hooks see the installed virtual ids, never the
                // temporary graph. Real removals still retain their rows.
                else if (!client.isInitializingVirtualInstanceValues && client.KeepsDepartedRows)
                {
                    foreach (string id in Ids)
                    {
                        client.EvictSharedEvaluationRow(id);
                        if (!client.sessionData.values.ContainsKey(id))
                            continue;
                        // The scope already records every temporary allocation,
                        // including nested construction. Do not rediscover its
                        // graph and member types for each discarded row.
                        client.NoteDeparture(NeoValueOwnership.Session, id, null);
                        client.sessionData.values.Remove(id);
                        client.IndexStoreRemove(NeoValueOwnership.Session, id);
                    }
                }
                else
                {
                    foreach (string id in Ids)
                    {
                        client.EvictSharedEvaluationRow(id);
                        // No departure to note, so one lookup both checks
                        // and removes the row.
                        if (!client.sessionData.values.Remove(id))
                            continue;
                        client.IndexStoreRemove(NeoValueOwnership.Session, id);
                    }
                }
                if (client.replayingVirtualInstanceAllocatedSessionValueIds != Ids)
                    client.ReturnIdSet(Ids);
            }
        }

        /// <summary>Every replay of a sparse root, prepared or installed.</summary>
        internal int VirtualReplayCount
        {
            get;
            private set;
        }

        private PreparedVirtualExpansion ExpandVirtualInstanceRootCore(ObjectMemberValue instanceRoot, bool prepareOnly = false, NeoValueOwnership? replayOwnership = null, NestedReplayBoundary? preparedBoundary = null, InlineConstruction? inline = null, ClassMember? placement = null)
        {
            long identityReads = Random.IdentityReadCount;
            using var randomFrame = Random.EnterIdentity(instanceRoot.id);
#if NEO_COMPOSE_PROFILING
            using var marker = ReplayRootMarker.Auto();
#endif
            VirtualReplayCount++;
            using var nestedReplay = BeginNestedReplay();
            var replayBoundary = preparedBoundary;
            if (replayBoundary is null)
                nestedReplayBoundaries.TryGetValue(instanceRoot.id, out replayBoundary);
            if (replayBoundary is not null
                && !NeoSemanticJson.MemberRowsEqual(replayBoundary.Root, instanceRoot, ignoreObjectFields: true))
            {
                // A new recipe owns its initializers. Retain the enclosing id
                // namespace, but never reapply the prior call-site fields.
                replayBoundary = new NestedReplayBoundary
                {
                    Root = instanceRoot,
                    NamespaceRoot = replayBoundary.NamespaceRoot,
                    OwnerRootId = replayBoundary.OwnerRootId,
                    IncomingAnswers = replayBoundary.IncomingAnswers,
                    Path = replayBoundary.Path,
                    IdentityScope = replayBoundary.IdentityScope,
                    Ownership = replayOwnership ?? replayBoundary.Ownership,
                };
            }
            NeoValueOwnership ownership = replayOwnership ?? replayBoundary?.Ownership ?? (TryGetValueOwnership(
                instanceRoot.id,
                out NeoValueOwnership resolvedOwnership)
                    ? resolvedOwnership
                    : ResolveAuthoredOwnership(instanceRoot.id, instanceRoot));
            using var allocations = new ReplayAllocationScope(this);
            ClassMember? placementMember = placement;
            if (placementMember is null)
                TryInferClassPlacement(instanceRoot, out placementMember);
            // P127 §12.1: a root that isn't a binding node reads its class's
            // bindings through its typeSource, one hop away.
            IReadOnlyDictionary<string, TypeBinding>? rootStamp = instanceRoot.typeSource is not null
                ? NeoTypeSources.TypeSourcedClassRowStamp(this, instanceRoot, instanceRoot.classId!)
                : instanceRoot.genericBindings;
            IReadOnlyDictionary<string, TypeBinding>? replayClassArguments =
                SlotClassArguments(placementMember, instanceRoot.classId!, rootStamp);
            NeoGeneratedTypesSupport.RuntimeConstructedClassValue constructed;
            ConstructionSnapshot? snapshot = null;
            bool identitySensitive = false;
            bool wasReplaying = isReplayingVirtualInstance;
            string? previousReplayingRootId = replayingVirtualInstanceRootId;
            string? previousReplayingClassId = replayingVirtualInstanceClassId;
            IReadOnlyDictionary<string, TypeBinding>?
                previousReplayingClassArguments =
                    replayingVirtualInstanceClassArguments;
            IReadOnlyDictionary<string, TypeBinding>?
                previousReplayingGenericBindings =
                    replayingVirtualInstanceGenericBindings;
            HashSet<string>? previousAllocatedSessionValueIds =
                replayingVirtualInstanceAllocatedSessionValueIds;
            Dictionary<string, string?>? previousPlacedValueSlots = replayPlacedValueSlots;
            replayPlacedValueSlots = null;
            isReplayingVirtualInstance = true;
            replayingVirtualInstanceRootId = instanceRoot.id;
            replayingVirtualInstanceClassId = instanceRoot.classId;
            replayingVirtualInstanceClassArguments = replayClassArguments;
            replayingVirtualInstanceGenericBindings = rootStamp;
            // Nested replay starts after the outer constructor published its
            // temporary Session graph. Keep the outer boundary so those rows
            // still await their remaining member initializers.
            if (!wasReplaying)
                replayingVirtualInstanceAllocatedSessionValueIds = allocations.Ids;
            using var savedValues = BeginSavedValueScope(instanceRoot.id, ownership);
            // A root's reads go to the capture around it. With none there,
            // or one nothing reads back, they are not collected at all.
            bool virtualRoot = IsVirtualInstanceRoot(instanceRoot);
            bool sampleVariant = virtualRoot && !wasReplaying && candidateReplay?.Plan.NewVariant == instanceRoot
                && replayBoundary == null && inline == null && ConsumedValueReads == null;
            HashSet<string> dependencyIds = unreadValueReads;
            ValueReadCapture? captureReads = null;
            var namespaceRoot = replayBoundary?.NamespaceRoot ?? instanceRoot;
            var rootScope = replayBoundary?.IdentityScope ?? new IdentityScope(namespaceRoot.id);
            var replayDefaults = ReplayDefaultGraph.Begin(this, instanceRoot,
                namespaceRoot, replayBoundary?.Path ?? "$", rootScope, ownership);
            ConstructorArguments? arguments = replayDefaults.Arguments;
            try
            {
#if NEO_COMPOSE_PROFILING
                using var constructMarker = ReplayConstructMarker.Auto();
#endif
                // Restoring a recipe already checked its inputs. Only the first
                // construction or a surrounding capture consumes the read set.
                var recipe = sampleVariant ? candidateReplay!.Plan.VariantRecipe ?? RepeatedVariant(instanceRoot) : null;
                if (ConsumedValueReads != null || sampleVariant && recipe == null)
                    dependencyIds = RentIdSet();
                captureReads = CaptureValueReads(dependencyIds);
                if (!virtualRoot)
                {
                    var declaration = (ClassMember)placementMember!.ShallowClone();
                    declaration.DeclaredClassId = instanceRoot.classId!;
                    if (!DerivesContentFromPlacementDefault(instanceRoot, declaration))
                        declaration.defaultValue = new ObjectMemberValueBase { value = new Dictionary<string, string>() };
                    constructed = NeoGeneratedTypesSupport.MaterializeStoredClassMemberDefault(
                        this, declaration, instanceRoot, rootStamp, declarationOnly: true);
                }
                else
                {
                    var nativeCalls = hostInvocations;
                    constructed = ReplayVirtualInstance(instanceRoot, placementMember, replayClassArguments, inline, nested: replayBoundary is not null, out snapshot, out identitySensitive, recipe);
                    if (sampleVariant && recipe == null && snapshot is { IdentitySensitive: false }
                        && nestedConstructedRoots is not { Count: > 0 } && nativeCalls == hostInvocations)
                        RememberVariant(snapshot, dependencyIds);
                    if (replayBoundary?.IncomingAnswers is { } incoming)
                    {
                        declarativeReplayReceiver = replayBoundary.OwnerRootId;
                        try
                        {
                            NeoMemberClassWritable replayed = ReplayView(constructed);
                            incoming.Apply(this, replayed);
                            constructed = new NeoGeneratedTypesSupport.RuntimeConstructedClassValue(replayed.value!, replayed.member);
                        }
                        finally { declarativeReplayReceiver = null; }
                    }
                }
            }
            catch (Exception error) when (error is not NeoConstructionRestart)
            {
                throw new InvalidOperationException(
                    $"P75 could not replay sparse instance '{instanceRoot.id}' of class '{instanceRoot.classId}'. {error.Message}",
                    error)
                {
                    Data = { [ReplayRootKey] = instanceRoot.id }
                };
            }
            finally
            {
                replayDefaults.Dispose();
                captureReads?.Dispose();
                if (!ReferenceEquals(dependencyIds, unreadValueReads))
                    ReturnIdSet(dependencyIds);
                isReplayingVirtualInstance = wasReplaying;
                replayingVirtualInstanceRootId = previousReplayingRootId;
                replayingVirtualInstanceClassId = previousReplayingClassId;
                replayingVirtualInstanceClassArguments =
                    previousReplayingClassArguments;
                replayingVirtualInstanceGenericBindings =
                    previousReplayingGenericBindings;
                replayingVirtualInstanceAllocatedSessionValueIds =
                    previousAllocatedSessionValueIds;
                replayPlacedValueSlots = previousPlacedValueSlots;
            }

            string temporaryRootId = constructed.value?.id
                ?? throw new InvalidOperationException(
                    $"P75 replay for '{instanceRoot.id}' produced no root row.");
            if (!sessionValues.TryGetValue(
                    temporaryRootId,
                    out MemberValue? expandedRoot))
            {
                throw new InvalidOperationException(
                    $"P75 replay for '{instanceRoot.id}' lost temporary root '{temporaryRootId}'.");
            }

            using var index = spareReplayIndex ?? new ReplayIndex(this);
            spareReplayIndex = null;
            VirtualExpansionNode graph;
#if NEO_COMPOSE_PROFILING
            using (ReplayIndexMarker.Auto())
#endif
            {
                if (InReplayBatch && prepareOnly)
                    index.ReuseIds(instanceRoot.id, namespaceRoot.id);
                graph = IndexVirtualExpansion(
                    namespaceRoot,
                    expandedRoot,
                    constructed.member,
                    replayBoundary?.Path ?? "$",
                    index.Ids,
                    index.Hash,
                    index.Environments,
                    replayIndex: index,
                    rootScope: rootScope,
                    arguments: arguments);
                index.Indexed = true;
            }
            if (replayBoundary is not null)
            {
                graph.virtualId = instanceRoot.id;
                RestoreNestedCallSiteFields(graph, replayBoundary);
            }
            var expansion = prepareOnly || isInitializingVirtualInstanceValues
                ? TakeExpansion(instanceRoot) : new PreparedVirtualExpansion(instanceRoot);
            expansion.Reserve(index.Ids.Count);
            expansion.RootOwnership = ownership;
            expansion.Construction = snapshot;
            if (unreadValueReads.Count != 0)
                throw new InvalidOperationException("A replay recorded reads into the set that stands for an unread capture.");
#if NEO_COMPOSE_PROFILING
            using (ReplayOverlayMarker.Auto())
#endif
            {
                OverlaySparseInstance(
                    expansion,
                    graph,
                    instanceRoot.id,
                    ownership,
                    instanceRoot);
                if (allocations.ExistingListenerProjections is { Count: > 0 } projections)
                    ResolveConstructedListenerProjections(projections, () => graph);
                RemapVirtualReplayIdentities(graph, expansion, allocations.ExistingListenerDefaults, index);
                if (expansion.HasIndependentRoot)
                    ComposeIndependentDeclarativeAnswers(graph, expansion, inlineReplayable: !identitySensitive);
                // P127 §12.1: the replay built its rows under an ownerless
                // temporary root. Place them under the instance's own root.
                Member rootMember = placementMember
                    ?? NeoGeneratedTypesSupport.UnplacedClassMember(this, instanceRoot.classId!, null, instanceRoot);
                NeoTypeSources.PlaceVirtual(
                    this,
                    instanceRoot,
                    rootMember,
                    expansion.Values,
                    expansion.ClassChildren,
                    () => ReplayParents(graph, instanceRoot.id, rootMember),
                    ownership,
                    expansion.Footprint);
                if (replayBoundary is not null)
                    expansion.Boundary = replayBoundary;
                else
                    PartitionNestedReplay(graph, expansion, instanceRoot, allocations.Ids);
                CollectSavedValues(graph, expansion);
            }
            if (Random.IdentityReadCount != identityReads)
                MarkIdentitySensitive(expansion);
            static void MarkIdentitySensitive(PreparedVirtualExpansion value)
            {
                value.IdentitySensitive = true;
                foreach (var nested in value.Nested)
                    MarkIdentitySensitive(nested);
            }
            if (prepareOnly)
                return expansion;
            HashSet<string>? releasedVirtualIds = null;
            if (virtualValueIdsByRoot.TryGetValue(
                    instanceRoot.id,
                    out HashSet<string>? priorVirtualIds))
            {
                // Wrapper nodes retain the row object they were built from.
                // A variant swap reuses stable virtual ids with new effective
                // values, so release the prior wrappers before replacing the
                // index or they keep serving the old variant indefinitely.
                releasedVirtualIds = new HashSet<string>(priorVirtualIds, StringComparer.Ordinal);
                DisposeWrappersTouchingRows(priorVirtualIds);
            }
            ClearVirtualInstanceRoot(instanceRoot.id);
            InstallVirtualExpansion(expansion);
            // The sweep above only covers ids that were ALREADY virtual.
            // A member the previous pass found materialized contributed no
            // prior id, so a pass that turns it back into a virtual one —
            // an imperative pin being cleared, an override being removed —
            // released nothing, and the wrapper still bound to that id
            // keeps serving the row it held when the override vanished
            // (null, since the shadow it named is gone). Release those too:
            // the release set is every id this root answers afterwards, not
            // just the ones it answered before.
            if (virtualValueIdsByRoot.TryGetValue(
                    instanceRoot.id,
                    out HashSet<string>? publishedVirtualIds))
            {
                if (releasedVirtualIds is null)
                    DisposeWrappersTouchingRows(publishedVirtualIds);
                else
                {
                    var newlyVirtualIds = new HashSet<string>(publishedVirtualIds, StringComparer.Ordinal);
                    newlyVirtualIds.ExceptWith(releasedVirtualIds);
                    if (newlyVirtualIds.Count > 0)
                        DisposeWrappersTouchingRows(newlyVirtualIds);
                }
            }
            return expansion;
        }

        /// <summary>
        /// P75 §6 — a stored root's expansion: its construction, then the
        /// declarative halves of the variant <c>ToVariant</c> last applied.
        /// </summary>
        private NeoGeneratedTypesSupport.RuntimeConstructedClassValue ReplayVirtualInstance(
            ObjectMemberValue root,
            ClassMember? placementMember,
            IReadOnlyDictionary<string, TypeBinding>? classArguments,
            InlineConstruction? inline,
            bool nested,
            out ConstructionSnapshot? snapshot,
            out bool identitySensitive, ConstructionSnapshot? recipe)
        {
            long identityReads = Random.IdentityReadCount;
            ConstructionSnapshot? restored = recipe ?? RestorableConstruction(root);
            NeoGeneratedTypesSupport.RuntimeConstructedClassValue constructed;
            if (restored is not null)
                constructed = RestoreConstruction(restored);
            else if (inline is not null)
                constructed = inline.Reuse(this);
            else
                constructed = ReplayVirtualConstruction(root, placementMember, classArguments);
            identitySensitive = restored?.IdentitySensitive ?? Random.IdentityReadCount != identityReads;
            // A restored snapshot stays as it was. An inline construction's
            // rows belong to the enclosing replay.
            snapshot = restored ?? (inline is null
                ? TakeConstructionSnapshot(root, constructed, identitySensitive, nested)
                : null);
            if (root.instanceAppliedVariantId is string appliedVariantId)
            {
                NeoMemberClassWritable node = ReplayView(constructed);
                NeoVariantSupport.ReplayAppliedVariant(this, appliedVariantId, node);
                return new NeoGeneratedTypesSupport.RuntimeConstructedClassValue(node.value!, node.member);
            }
            return constructed;
        }

        private NeoMemberClassWritable ReplayView(NeoGeneratedTypesSupport.RuntimeConstructedClassValue constructed) =>
            new(this, constructed.member, constructed.value.id, NeoValueOwnership.Session, bindsOnRead: true);

        private NeoGeneratedTypesSupport.RuntimeConstructedClassValue ReplayVirtualConstruction(
            ObjectMemberValue root,
            ClassMember? placementMember,
            IReadOnlyDictionary<string, TypeBinding>? classArguments)
        {
            VirtualConstructionCount++;
            if (root.instanceVariantId is not null)
            {
                VariantRecord? variant = NeoVariantSupport.ResolveRecord(
                    this,
                    root.classId!,
                    root.instanceVariantId);
                object? lookupRow = null;
                if (root.instanceVariantRowValueId is string lookupRowId)
                {
                    lookupRow = UnwrapVirtualReplayRow(lookupRowId);
                }
                var node = NeoVariantSupport.InitializeNode(
                    this,
                    root.classId!,
                    variant,
                    lookupRow,
                    root.instanceVariantRowValueId);
                return new NeoGeneratedTypesSupport.RuntimeConstructedClassValue(node.value!, node.member);
            }

            if (DerivesContentFromPlacementDefault(root, placementMember))
            {
                using var randomFrame = Random.EnterIdentity(root.id);
                return NeoGeneratedTypesSupport.MaterializeStoredClassMemberDefault(
                    this,
                    placementMember!,
                    root,
                    replayingVirtualInstanceGenericBindings);
            }

            ConstructorRecord? constructor = null;
            if (root.instanceConstructorId is string constructorId)
            {
                if (!data.constructors.TryGetValue(
                        constructorId,
                        out constructor)
                    || constructor.classId != root.classId)
                {
                    throw new InvalidOperationException(
                        $"Instance names missing constructor '{constructorId}'.");
                }
            }
            Dictionary<string, JToken?> stored = root.constructorArgs
                ?? (constructor is null
                    ? new Dictionary<string, JToken?>()
                    : throw new InvalidOperationException(
                        "Instance has no constructorArgs creation data."));
            var replayArguments = new List<NeoDeclaredConstructorArgument>();
            // Replay's arguments arrive closed (stamp over placement), and
            // the server's virtual-instance graph reads them with no owner env.
            // A class with no arguments has one such environment, which the
            // construction below resolves from the same cache.
            IReadOnlyDictionary<string, NeoGenericEnvEntry> genericEnv =
                NeoGeneratedTypesSupport.ResolveRuntimeInstanceEnv(
                    this,
                    root.classId!,
                    classArguments);
            if (constructor is not null)
            {
                for (int index = 0; index < constructor.argumentTypes.Length; index++)
                {
                    FunctionArgumentTypeInfo argument = constructor.argumentTypes[index];
                    string parameterId = ConstructorParameterId(constructor, index);
                    bool present = stored.TryGetValue(parameterId, out JToken? value);
                    bool outArgument = NeoScript.NeoConstructorOut.Validate(argument, value, parameterId);
                    if (!present)
                    {
                        if (NeoParameterDefaults.HasDefault(argument))
                            continue;
                        throw new InvalidOperationException(
                            $"Constructor '{constructor.id}' is missing argument '{parameterId}'.");
                    }
                    TypeInfo replayType =
                        NeoNSFunctionRuntime.ResolveInvocationTypeInfo(
                            this,
                            argument,
                            genericEnv);
                    replayArguments.Add(new NeoDeclaredConstructorArgument(
                        argument.name,
                        outArgument ? NeoScript.NeoConstructorOut.Replay(this, replayType) : VirtualReplayArgument(value, replayType)));
                }
            }
            return NeoGeneratedTypesSupport.EvaluateStoredDeclaredConstructor(
                this,
                root.classId!,
                root.instanceConstructorId,
                replayArguments.ToArray(),
                classArguments,
                root.genericBindings,
                constructor is null ? null : stored);
        }

        /// <summary>
        /// The web's declaration-default replay rule. An implicit construction
        /// pair records no creation choice beyond "use the position's
        /// declaration"; when that Class member carries authored content,
        /// replaying bare <c>new C()</c> would silently discard it.
        /// </summary>
        private static bool DerivesContentFromPlacementDefault(
            ObjectMemberValue root,
            ClassMember? placementMember)
        {
            if (placementMember?.Payload == NeoMemberPayloadKind.Partial)
                return false;
            if (placementMember?.defaultValue?.value is not { } fields
                || (fields.Count == 0 && placementMember.defaultValue.changeListeners is not { Count: > 0 }))
                return false;
            string effectiveClassId = placementMember.RowClassId(placementMember.defaultValue.classId);
            if (effectiveClassId != root.classId)
                return false;
            if (root.instanceVariantId is not null)
                return false;
            if (root.instanceConstructorId is not null)
                return false;
            return root.constructorArgs is null || root.constructorArgs.Count == 0;
        }

        /// <summary>
        /// The <see cref="MemberValue.constructorArgs"/> key for one declared
        /// parameter: the compiled action's own parameter id when it has one
        /// (slots 0 and 1 are <c>__this__</c> and <c>__root__</c>), and a
        /// positional fallback otherwise.
        /// </summary>
        internal static string ConstructorParameterId(
            ConstructorRecord constructor,
            int index)
        {
            Variable[] parameters = constructor.action?.parameters
                ?? Array.Empty<Variable>();
            return index + 2 < parameters.Length
                && !string.IsNullOrEmpty(parameters[index + 2].id)
                    ? parameters[index + 2].id
                    : $"__arg_{index}__";
        }

        private object? VirtualReplayArgument(
            JToken? token,
            TypeInfo typeInfo)
        {
            if (token is null || token.Type is JTokenType.Null or JTokenType.Undefined)
            {
                return null;
            }
            if (typeInfo is ClassTypeInfo variantType
                && NeoReferenceTypes.IsVariantClass(this, variantType.classId))
            {
                VariantRefValue? selection = token.ToObject<VariantRefValue>();
                if (selection is null)
                {
                    throw new InvalidOperationException("Constructor variant argument has no selection.");
                }
                if (string.IsNullOrEmpty(selection.classId))
                {
                    throw new InvalidOperationException("Constructor variant argument has no target class id.");
                }
                return new NeoVariantReference(selection.classId, selection.variantId, selection.rowValueId);
            }
            if (typeInfo.type == MemberKind.Generic)
                throw new InvalidOperationException($"Constructor parameter \"{(typeInfo as FunctionArgumentTypeInfo)?.name}\" replays with an unclosed type parameter.");
            if (token.Type == JTokenType.String
                && NeoTypeSources.ConstructorArgumentStoresRow(typeInfo))
            {
                string valueId = token.Value<string>()!;
                var reads = ConsumedValueReads;
                using var metadataReads = SuppressValueReads();
                if (!TryReadReplayArgument(valueId, out MemberValue? row))
                {
                    throw new InvalidOperationException(
                        $"Constructor argument references missing value '{valueId}'.");
                }
                if (!TryGetValueOwnership(
                        valueId,
                        out NeoValueOwnership ownership))
                {
                    throw new InvalidOperationException(
                        $"Constructor argument value '{valueId}' has no resolvable storage ownership, so the instance cannot be replayed against it.");
                }
                reads?.Add(row is ObjectMemberValue { classId: not null } ? "identity:" + valueId : valueId);
                // Decode aggregates in the constructor context so nested row views keep their reference metadata.
                return new NeoConstructorValueReference(valueId, ownership);
            }
            return typeInfo.type switch
            {
                MemberKind.Int => token.ToObject<int>(),
                MemberKind.Float => StoredFloatArgument(token),
                MemberKind.Decimal => StoredDecimalArgument(token),
                MemberKind.Bool => token.ToObject<bool>(),
                MemberKind.NSDelegate => token.ToObject<NeoDelegateValue>(NeoInterningJsonReader.ProjectSerializer),
                MemberKind.NSAction => token.ToObject<NeoActionValue>(NeoInterningJsonReader.ProjectSerializer),
                MemberKind.Vector2 or MemberKind.Vector2Int =>
                    token.ToObject<NeoVector2Value>(),
                MemberKind.Vector3 or MemberKind.Vector3Int =>
                    token.ToObject<NeoVector3Value>(),
                MemberKind.Color => token.ToObject<NeoColorValue>(),
                MemberKind.Sprite => token.ToObject<SpriteValue>(),
                MemberKind.Audio => token.ToObject<FileValue>(),
                // Float entries and tuple elements read back by their type.
                _ => NeoStoredNumberJsonConverter.ReadTyped(NeoJsonRuntimeValue.From(token), typeInfo),
            };
        }

        /// <summary>A float argument's stored payload (P127 §12.1): a finite number or a symbol string.</summary>
        internal static double StoredFloatArgument(JToken token)
        {
            if (!NeoStoredFloat.TryDecode(token, out double value))
            {
                throw new InvalidOperationException(
                    $"Constructor argument '{token}' must be a finite number or one of \"NaN\", \"Infinity\", \"-Infinity\" and \"-0\".");
            }
            return value;
        }

        /// <summary>
        /// A decimal argument as the evaluator holds it: its canonical
        /// string (P127 §3.4). A number was written by an SDK before P127 as
        /// the decimal's double, so it reads back as that double's decimal.
        /// </summary>
        internal static string StoredDecimalArgument(JToken token)
        {
            if (token.Type is JTokenType.Integer or JTokenType.Float)
                return NeoDecimalValues.Format((decimal)token.Value<double>());
            if (token.Type != JTokenType.String || NeoDecimalValues.GetViolation(token.Value<string>()!) != NeoDecimalValues.Violation.None)
            {
                throw new InvalidOperationException(
                    $"Constructor argument '{token}' must be a canonical decimal string.");
            }
            return token.Value<string>()!;
        }

        private object UnwrapVirtualReplayRow(string valueId)
        {
            var referenceReads = ConsumedValueReads;
            using var wrapperReads = SuppressValueReads();
            if (!TryReadReplayArgument(valueId, out MemberValue? row))
            {
                throw new InvalidOperationException(
                    $"Constructor argument references missing value '{valueId}'.");
            }
            referenceReads?.Add(row is ObjectMemberValue { classId: not null } ? "identity:" + valueId : valueId);
            // Defaulting to Asset here would read a Save/Session argument row
            // through the immutable store and silently replay the instance
            // from the wrong layer. The row exists (the lookup above
            // succeeded), so an unresolvable ownership is an index defect, not
            // a value the caller can be given.
            if (!TryGetValueOwnership(valueId, out NeoValueOwnership ownership))
            {
                throw new InvalidOperationException(
                    $"Constructor argument value '{valueId}' has no resolvable storage ownership, so the instance cannot be replayed against it.");
            }
            var ctx = new NSGetterEvaluator.Context(
                this,
                thisValue: null,
                rootValue: null,
                valueOwnership: ownership);
            ctx = ctx.WithRoot(NeoScriptValueMarshaller.ResolveRoot(this, ctx));
            return NSGetterEvaluator.UnwrapRow(row, ctx, ownership)
                ?? throw new InvalidOperationException(
                    $"Constructor argument value '{valueId}' resolved to null.");
        }

        private VirtualExpansionNode IndexVirtualExpansion(
            ObjectMemberValue instanceRoot,
            MemberValue row,
            Member member,
            string path,
            Dictionary<string, string> claimedVirtualIds,
            SHA1 replayIdHash,
            Dictionary<MemberValue, IReadOnlyDictionary<string, NeoGenericEnvEntry>> environments,
            ReplayChildPath? cachedPath = null,
            ReplayIndex? replayIndex = null,
            VirtualExpansionNode? parent = null,
            ReplayEdge edge = ReplayEdge.Field,
            IdentityScope? rootScope = null,
            IdentityScope? outerScope = null,
            ConstructorArguments? arguments = null)
        {
            IdentityScope scope = parent?.childScope ?? outerScope ?? rootScope ?? new IdentityScope(instanceRoot.id);
            string? source = string.IsNullOrEmpty(row.sourceValueId) ? null : row.sourceValueId;
            // An argument is its own source, as it is for its copies.
            if (arguments?.Contains(row.id) == true)
                source = row.id;
            bool copiesArgument = scope.CopiesArgument || source is not null && arguments?.ContainsPart(source) == true;
            // A write to the argument changes what a copy of it names, so only
            // the place of a field in that copy is stable.
            if (copiesArgument && edge == ReplayEdge.Field)
                source = null;
            // An expansion starts at the row its scope starts at, inside the
            // scope that row already names, or at a child of such a row.
            bool startsScope = parent is null && outerScope is null;
            string sourceIdentity;
            string virtualId;
            if (startsScope && scope.PathLength == path.Length)
            {
                sourceIdentity = scope.Identity ?? source ?? PositionalIdentity(member, path, cachedPath, scope);
                virtualId = scope.Id;
                claimedVirtualIds[virtualId] = path;
            }
            else
            {
                sourceIdentity = source ?? PositionalIdentity(member, path, cachedPath, scope);
                // A source two rows of a scope share cannot own one id, so the
                // second adds its position. A list entry first tries its list's
                // position alone: its index moves when its siblings do.
                if ((source is not null && scope.PositionalLength != 0 || !Claim(sourceIdentity, out virtualId!))
                    && (source is null || edge != ReplayEdge.ListEntry
                        || !Claim(PositionName(string.Empty, source, parent!.path, scope), out virtualId!)))
                {
                    sourceIdentity = PositionName(string.Empty, source ?? sourceIdentity, path, scope);
                    virtualId = DerivedId(sourceIdentity);
                    claimedVirtualIds[virtualId] = path;
                }
            }
            Member payloadMember = ExpansionPayloadMember(row, member);
            var node = replayIndex?.NextNode() ?? new VirtualExpansionNode();
            node.row = row;
            node.member = member;
            node.payloadMember = payloadMember;
            node.path = path;
            node.virtualId = virtualId;
            node.source = source;
            node.identity = sourceIdentity;
            node.identityScope = scope;
            node.parent = parent;
            node.partition = PartitionOf(node);
            node.childScope = startsScope
                ? scope
                : scope.Child(edge != ReplayEdge.Field, source is null ? null : sourceIdentity, virtualId, path, copiesArgument);

            ReplayChildPaths? childPaths = null;
            // Replay rows live in temporary Session storage, including immutable
            // members. Read the constructed graph directly: read-only wrappers
            // select Asset storage and can omit those temporary children.
            if (payloadMember is ClassMember classMember && row is ObjectMemberValue { value: not null } classRow)
            {
                string classId = classMember.RowClassId(classRow.classId);
                IList<MergedSchemaEntry> surface = ResolveInstanceSurfaceSchema(classId);
                Member?[]? declarations = SurfaceDeclarations(surface);
                for (int index = 0; index < surface.Count; index++)
                {
                    MergedSchemaEntry entry = surface[index];
                    bool constructed = classRow.value.TryGetValue(entry.schemaKey, out var childId);
                    if (!constructed && classMember.Payload == NeoMemberPayloadKind.Partial)
                        continue;
                    Member? declaration = declarations?[index];
                    if (declaration is null && TryGetMember(entry.memberId, out declaration) && declarations is not null)
                        declarations[index] = declaration;
                    if (declaration is null
                        || TryResolveOwnedChildMember(classRow, classMember, entry.schemaKey, environments, declaration) is not Member childMember)
                        continue;
                    // A null Class default is the one declared default a
                    // construction stores no row for. A slot that can hold
                    // another store's value needs the deterministic id a write
                    // materializes under: under an Asset record that id is the
                    // only place a Save or Session overlay row can live. An
                    // inheriting slot shares its parent's store, so the parent
                    // links its writes, and an immutable one rejects them.
                    if (!constructed && !CanHoldOverlayClassValue(childMember))
                        continue;
                    childPaths ??= IndexedChildPaths(path);
                    ReplayChildPath? cached = childPaths?.Class(entry.schemaKey);
                    string childPath = cached?.Path ?? AppendVirtualPath(path, "class", "schemaKey", entry.schemaKey);
                    VirtualExpansionNode child = constructed
                        ? Child(childId!, childMember, childPath, cached)
                        : NullClassChild(childMember, childPath, cached);
                    child.schemaKey = entry.schemaKey;
                    node.EnsureClassChildren(classRow.value.Count);
                    node.classChildren[entry.schemaKey] = child;
                }
            }
            else if (payloadMember is TupleMember tuple && row is ArrayMemberValue tupleRow && tupleRow.value is not null)
            {
                if (tupleRow.value.Length > 0)
                {
                    node.EnsureListChildren(tupleRow.value.Length);
                    childPaths = IndexedChildPaths(path);
                }
                for (int index = 0; index < tupleRow.value.Length; index++)
                {
                    Member element = TryResolveTupleElementMember(tuple, row, index)
                        ?? throw new InvalidOperationException($"Missing tuple element declaration at {index}.");
                    node.listChildren.Add(IndexedChild(tupleRow.value[index], element, index));
                }
            }
            else if (payloadMember is ListMember list && row is ArrayMemberValue array)
            {
                if (TryResolveCollectionEntryMember(list, row) is not Member entry)
                    throw new InvalidOperationException($"Missing list entry declaration '{list.entryMemberId}'.");
                IReadOnlyList<string> ids = IsUnorderedList(list) ? GetUnorderedListEntryIds(row.id,
                    replayAllocationScope?.UnorderedEntryOrder is null ? null : replayAllocationScope) : array.value ?? Array.Empty<string>();
                if (ids.Count > 0)
                {
                    node.EnsureListChildren(ids.Count);
                    childPaths = IndexedChildPaths(path);
                }
                int entryIndex = 0;
                foreach (var id in ids)
                    node.listChildren.Add(IndexedChild(id, entry, entryIndex++));
            }
            else if (payloadMember is DictionaryMember dictionary && row is ObjectMemberValue entries)
            {
                if (TryResolveCollectionEntryMember(dictionary, row) is not Member entry)
                    throw new InvalidOperationException($"Missing dictionary entry declaration '{dictionary.entryMemberId}'.");
                if (entries.value is { Count: > 0 } values)
                {
                    if (TryResolveDictionaryKeyMember(dictionary, row) is Member key)
                    {
                        // Temporary row ids change on each replay. Like the web,
                        // use adjacent indexed paths for each key and its value.
                        node.EnsureListChildren(2 * values.Count);
                        childPaths = IndexedChildPaths(path);
                        foreach (var pair in values)
                        {
                            node.listChildren.Add(IndexedChild(pair.Key, key, node.listChildren.Count));
                            node.listChildren.Add(IndexedChild(pair.Value, entry, node.listChildren.Count));
                        }
                    }
                    else
                    {
                        node.EnsureDictionaryChildren(values.Count);
                        foreach (var pair in values)
                            node.dictionaryChildren[pair.Key] = Child(pair.Value, entry,
                                AppendVirtualPath(path, "dictionary", "key", pair.Key), edge: ReplayEdge.KeyedEntry);
                    }
                }
            }
            if (OwnedComparerValueId(row) is string comparerId)
            {
                if (ResolveValueRow(comparerId) is not ObjectMemberValue { classId: { } comparerClass } comparerRow)
                    throw new InvalidOperationException($"Replay lost comparer '{comparerId}' at '{path}'.");
                var comparerMember = NeoGeneratedTypesSupport.UnplacedClassMember(this, comparerClass, null, comparerRow);
                childPaths ??= IndexedChildPaths(path);
                ReplayChildPath? cached = childPaths?.Class("@comparer");
                node.comparerChild = Child(comparerId, comparerMember,
                    cached?.Path ?? AppendVirtualPath(path, "class", "schemaKey", "@comparer"), cached);
            }
            VirtualExpansionNode IndexedChild(string id, Member childMember, int index)
            {
                ReplayChildPath? cached = childPaths?.Index(index);
                return Child(id, childMember, cached?.Path ?? AppendVirtualPath(path, "list", "index",
                    index.ToString(System.Globalization.CultureInfo.InvariantCulture), numericValue: true), cached, ReplayEdge.ListEntry);
            }
            VirtualExpansionNode Child(string id, Member childMember, string childPath, ReplayChildPath? cached = null, ReplayEdge edge = ReplayEdge.Field)
            {
                MemberValue childRow = ReplayTemporaryRow(id) ?? ResolveValueRow(id)
                    ?? throw new InvalidOperationException($"Replay lost child '{id}' at '{childPath}'.");
                return IndexVirtualExpansion(instanceRoot, childRow, childMember, childPath, claimedVirtualIds,
                    replayIdHash, environments, cached, replayIndex, node, edge, arguments: arguments);
            }
            VirtualExpansionNode NullClassChild(Member childMember, string childPath, ReplayChildPath? cached)
            {
                // The null row has no replay identity of its own, so its id is
                // positional, and it takes that id once indexing derives it.
                MemberValue nullRow = MemberValueFactory.CreateFromDefault(
                    childMember, string.Empty, instanceRoot.createdAt, instanceRoot.updatedAt)!;
                var child = IndexVirtualExpansion(instanceRoot, nullRow, childMember, childPath,
                    claimedVirtualIds, replayIdHash, environments, cached, replayIndex, node, arguments: arguments);
                nullRow.id = child.virtualId;
                return child;
            }
            string DerivedId(string identity) =>
                replayIndex?.PreviousIds.GetValueOrDefault((scope.Id, identity))
                    ?? VirtualValueId(scope.Id, identity, replayIdHash);
            bool Claim(string identity, out string id)
            {
                sourceIdentity = identity;
                id = DerivedId(identity);
                // An argument can be stored where a field that copies it goes.
                if (member is not ClassMember && arguments?.TakesDerivedId(id) == true)
                    return false;
                return claimedVirtualIds.TryAdd(id, path) || claimedVirtualIds[id] == path;
            }
            return node;
        }

        /// <summary>
        /// A row the active replay allocated, read straight from the Session
        /// store. The scope removes it right after indexing, so a read through
        /// <see cref="ValueNode"/> would make a node only to drop it again.
        /// Every other case takes <see cref="ResolveValueRow(string)"/>.
        /// </summary>
        private MemberValue? ReplayTemporaryRow(string id)
        {
            // A candidate, a read plan or a departed node can answer for the
            // id instead of the store. A published row always wins over a
            // staged default, so those need no check.
            if (candidateReplay is not null
                || candidateReadPlan is not null
                || departedNodes.Count != 0
                || replayAllocationScope is not { } scope
                || !scope.Ids.Contains(id)
                || !sessionData.values.TryGetValue(id, out MemberValue? row))
                return null;
            NoteValueRead(id);
            return row;
        }

        /// <summary>
        /// The slot controls ownership; a box's held type, or the class of an
        /// <c>object</c> slot's class row, controls its child graph (P127 §1.3).
        /// </summary>
        private Member ExpansionPayloadMember(MemberValue row, Member member)
        {
            if (row.valueType is { } heldType)
                return TypeRules.Box(heldType).Member ?? member;
            if (member is ObjectMember && row is ObjectMemberValue { classId: { Length: > 0 } heldClassId })
                return NeoGeneratedTypesSupport.UnplacedClassMember(this, heldClassId, null, row);
            return member;
        }

        private static bool CanHoldOverlayClassValue(Member member)
        {
            return member.Storage is not (NeoMemberStorage.Inherit or NeoMemberStorage.Immutable)
                && member.Mutability != NeoMemberMutabilityKind.ReadOnly
                && MemberValueFactory.IsLiteralNullClassDefault(member);
        }

        /// <summary>
        /// Points replayed delegate receivers and P112 reference selections at
        /// the effective rows their replay's temporary rows stand for.
        /// </summary>
        private void RemapVirtualReplayIdentities(VirtualExpansionNode root, PreparedVirtualExpansion expansion,
            NeoChangeListenerMap? listenerDefaults, ReplayIndex replayIndex)
        {
            // Path claims are finished. Reuse their storage for the same graph's ids.
            var identities = replayIndex.Ids;
            identities.Clear();
            var scopes = listenerDefaults is { Count: > 0 } ? new Dictionary<string, NeoValueOwnership>() : null;
            List<DelegateMemberValue>? selectors = null;
            List<ArrayMemberValue>? selections = null;
            List<(ObjectMemberValue row, ClassMember? member)>? constructions = null;
            var pending = replayIndex.Pending;
            pending.Push(root);
            while (pending.Count > 0)
            {
                VirtualExpansionNode node = pending.Pop();
                if (node.effectiveId is null)
                    continue;
                identities[node.row.id] = node.effectiveId;
                if (scopes is not null)
                    scopes[node.row.id] = node.effectiveOwnership;
                if (expansion.Values.TryGetValue(node.effectiveId, out MemberValue? row))
                {
                    if (row is ObjectMemberValue { constructorArgs: { Count: > 0 } } construction)
                        (constructions ??= new()).Add((construction, node.member as ClassMember));
                    if (row is DelegateMemberValue selector)
                        (selectors ??= new()).Add(selector);
                    else if (node.payloadMember is LookupMember && row is ArrayMemberValue { value: not null } selection)
                        (selections ??= new()).Add(selection);
                }
                if (!node.HasChildren)
                    continue;
                foreach (var child in node.classChildren.Values)
                    pending.Push(child);
                foreach (var child in node.listChildren)
                    pending.Push(child);
                foreach (var child in node.dictionaryChildren.Values)
                    pending.Push(child);
                if (node.comparerChild is not null)
                    pending.Push(node.comparerChild);
            }
            // Replay's temporary rows are removed next. Preserve bindings to the
            // effective stored/virtual instance, including forward sibling targets.
            if (selectors is not null)
            {
                foreach (DelegateMemberValue selector in selectors)
                {
                    if (selector.value?.valueId is { } receiver
                        && identities.TryGetValue(receiver, out string? effective))
                        selector.value.valueId = effective;
                }
            }
            if (selections is not null)
            {
                foreach (ArrayMemberValue selection in selections)
                {
                    string[] ids = (string[])selection.value!.Clone();
                    for (int index = 0; index < ids.Length; index++)
                    {
                        if (identities.TryGetValue(ids[index], out string? effective))
                            ids[index] = effective;
                    }
                    selection.value = ids;
                }
            }
            string? Resolve(string id) => identities.GetValueOrDefault(id);
            if (constructions is not null)
            {
                foreach (var (row, member) in constructions)
                    RemapConstructedReferences(row, member, Resolve);
            }
            if (scopes is null)
                return;
            foreach (var owner in listenerDefaults!)
            {
                if (!identities.TryGetValue(owner.Key, out string? effectiveOwner))
                    continue;
                var entry = new Dictionary<string, NeoDelegateValue[]>(StringComparer.Ordinal);
                foreach (var member in owner.Value)
                {
                    var targets = new NeoDelegateValue[member.Value.Length];
                    for (int index = 0; index < targets.Length; index++)
                    {
                        NeoDelegateValue target = member.Value[index].PersistedCopy();
                        if (target.valueId is string receiver && identities.TryGetValue(receiver, out string? effectiveReceiver))
                            target.valueId = effectiveReceiver;
                        targets[index] = target;
                    }
                    entry[member.Key] = targets;
                }
                expansion.ListenerDefaults[(scopes[owner.Key], effectiveOwner)] = entry;
            }
        }

        private void RemapConstructedReferences(ObjectMemberValue row, ClassMember? member,
            Func<string, string?> resolve)
        {
            if (row.instanceConstructorId is not string constructorId
                || !data.constructors.TryGetValue(constructorId, out var constructor))
                return;
            IReadOnlyDictionary<string, NeoGenericEnvEntry>? environment = null;
            for (int index = 0; index < constructor.argumentTypes.Length; index++)
            {
                string parameterId = ConstructorParameterId(constructor, index);
                if (!row.constructorArgs!.TryGetValue(parameterId, out var argument)
                    || argument?.Type != JTokenType.String)
                    continue;
                if (resolve(argument.Value<string>()!) is not { } effective)
                    continue;
                environment ??= NeoGenericResolution.SlotRowEnv(this, member, null, row.genericBindings, constructor.classId);
                var parameter = NeoNSFunctionRuntime.ResolveInvocationTypeInfo(this,
                    constructor.argumentTypes[index], environment);
                if (parameter.type == MemberKind.Reference)
                    row.constructorArgs[parameterId] = effective;
            }
        }

        /// <summary>
        /// The partition of a row <paramref name="rootId"/>'s construction
        /// places. <paramref name="known"/> starts with the root's own, and
        /// keeps the answer for each row above this one.
        /// </summary>
        private string? ConstructedMapKey(string valueId, string rootId, Dictionary<string, string?> known)
        {
            if (known.TryGetValue(valueId, out string? mapKey))
                return mapKey;
            mapKey = TryCommittedPlacement(valueId, out VirtualClassPlacement placement) && placement.parentValueId != valueId
                ? ResolveCreatedValueMapKey(
                    placement.member,
                    ConstructedMapKey(placement.parentValueId, rootId, known),
                    placement.parentValueId)
                : known[rootId];
            known[valueId] = mapKey;
            return mapKey;
        }

        /// <summary>
        /// A moved object keeps its expansion, whose rows follow it into its
        /// new partition. Later writes over them inherit that stamp.
        /// </summary>
        private void RestampMovedExpansions(NeoWritePlan plan)
        {
            foreach (var pair in plan.Rows)
                if (plan.HasExplicitPartition(pair.Key) && pair.Value is ObjectMemberValue root
                    && plan.AdoptedPartitions?.ContainsKey(root.id) != true)
                    RestampExpansion(root.id, root.id, new Dictionary<string, string?> { [root.id] = root.mapKey });
        }

        private void RestampExpansion(string expansionId, string rootId, Dictionary<string, string?> known)
        {
            if (virtualValueIdsByRoot.TryGetValue(expansionId, out var ids))
                foreach (string id in ids)
                    if (rowIndex[id].row is { } row)
                    {
                        row.mapKey = ConstructedMapKey(id, rootId, known);
                        if (sessionData.values.TryGetValue(id, out MemberValue? session))
                            session.mapKey = row.mapKey;
                    }
            if (nestedReplayRootsByOwner.TryGetValue(expansionId, out var nested))
                foreach (string nestedId in nested)
                    RestampExpansion(nestedId, rootId, known);
        }

        private static VirtualExpansionNode? PartitionOf(VirtualExpansionNode node) =>
            node.parent is not null && node.member.storageKey is not null ? node : node.parent?.partition;

        private string? VirtualMapKey(VirtualExpansionNode? partition, ObjectMemberValue instanceRoot) =>
            partition is null
                ? instanceRoot.mapKey
                : ResolveCreatedValueMapKey(
                    partition.member,
                    VirtualMapKey(partition.parent!.partition, instanceRoot),
                    partition.parent.effectiveId ?? partition.parent.virtualId);

        private MemberValue RewriteVirtualRow(
            VirtualExpansionNode node,
            ObjectMemberValue instanceRoot)
        {
            // The index holds this row's replacement links, so only its
            // identity is copied. An ordered list or tuple gets a new entry
            // array below, so the clone need not copy the old one. The clone
            // gets its own argument map but the same tokens: argument tokens
            // are replaced, never edited in place, so a deep copy buys nothing.
            bool rewritesEntries = node.row is ArrayMemberValue { value: not null }
                && (node.payloadMember is TupleMember || node.payloadMember is ListMember ordered && !IsUnorderedList(ordered));
            MemberValue clone;
            if (node.row is ObjectMemberValue { value: not null }
                && node.payloadMember is ClassMember or DictionaryMember)
            {
                var children = node.payloadMember is ClassMember ? node.classChildren : node.dictionaryChildren;
                clone = new ObjectMemberValue { value = new Dictionary<string, string>(children.Count + node.listChildren.Count / 2) };
                CopyRowIdentity(node.row, clone, sharesArgumentTokens: true);
            }
            else
                clone = CloneValueRow(node.row, sharesArrayEntries: rewritesEntries, sharesArgumentTokens: true);
            clone.id = node.virtualId;
            clone.createdAt = instanceRoot.createdAt;
            clone.updatedAt = instanceRoot.updatedAt;
            clone.mapKey = VirtualMapKey(node.partition, instanceRoot);
            if (node.comparerChild is { } comparer)
                clone.comparer!.valueId = comparer.virtualId;
            if (node.parent?.payloadMember is ListMember parentList
                && IsUnorderedList(parentList))
            {
                clone.containerId = node.parent.virtualId;
            }
            switch (clone)
            {
                case ObjectMemberValue obj when obj.value is not null:
                    if (node.payloadMember is ClassMember or DictionaryMember)
                    {
                        var children = node.payloadMember is ClassMember ? node.classChildren : node.dictionaryChildren;
                        obj.value.Clear();
                        foreach (var pair in children)
                            obj.value.Add(pair.Key, pair.Value.virtualId);
                        for (int i = 0; i < node.listChildren.Count; i += 2)
                            obj.value.Add(node.listChildren[i].virtualId, node.listChildren[i + 1].virtualId);
                        if (node.payloadMember is ClassMember && obj.constructorArgs is not null)
                        {
                            foreach (var link in
                                EnumerateConstructorSettledAggregateLinks(
                                    obj,
                                    node.member,
                                    includeMaterializedChildren: true))
                            {
                                if (!node.classChildren.TryGetValue(
                                        link.schemaKey,
                                        out VirtualExpansionNode? child)
                                    || child.row.id != link.valueId)
                                {
                                    continue;
                                }
                                obj.constructorArgs[link.parameterId] =
                                    new JValue(child.virtualId);
                            }
                        }
                    }
                    break;
                case ArrayMemberValue array when rewritesEntries:
                    {
                        // The clone still shares the temporary row's array,
                        // which the placement index keeps, so never write into it.
                        int count = node.listChildren.Count;
                        string[] entries = count == 0 ? Array.Empty<string>() : new string[count];
                        for (int i = 0; i < count; i++)
                            entries[i] = node.listChildren[i].virtualId;
                        array.value = entries;
                    }
                    break;
            }
            return clone;
        }

        private PreparedVirtualExpansion? spareExpansion;

        private PreparedVirtualExpansion TakeExpansion(ObjectMemberValue root)
        {
            if (spareExpansion is not { } expansion)
                return new PreparedVirtualExpansion(root);
            spareExpansion = null;
            expansion.Root = root;
            return expansion;
        }

        // Once the caller has finished publishing, only the rows and individual
        // link maps survive. Keep the outer tables for the next replay.
        private void RecycleExpansion(PreparedVirtualExpansion expansion)
        {
            if (spareExpansion is null && expansion.Placements.EnsureCapacity(0) <= 128
                && expansion.Values.EnsureCapacity(0) <= 128)
            {
                expansion.ReleaseInstalledState();
                spareExpansion = expansion;
            }
        }

        private class ExpansionRows
        {
            internal static readonly ExpansionRows Empty = new();
            internal readonly Dictionary<(NeoValueOwnership scope, string ownerId), Dictionary<string, NeoDelegateValue[]>> ListenerDefaults = new();
            internal readonly Dictionary<string, MemberValue> Values = new();
            internal readonly Dictionary<string, NeoValueOwnership> Ownership = new();
            internal readonly Dictionary<string, Dictionary<string, string>> ClassChildren = new();
            internal readonly Dictionary<string, VirtualClassPlacement> Placements = new();

            internal void Include(PreparedVirtualExpansion expansion)
            {
                foreach (var pair in expansion.ListenerDefaults)
                    ListenerDefaults[pair.Key] = pair.Value;
                foreach (var pair in expansion.Values)
                    Values[pair.Key] = pair.Value;
                foreach (var pair in expansion.Ownership)
                    Ownership[pair.Key] = pair.Value;
                foreach (var pair in expansion.ClassChildren)
                    ClassChildren[pair.Key] = pair.Value;
                foreach (var pair in expansion.Placements)
                    Placements[pair.Key] = pair.Value;
            }

            internal void Exclude(PreparedVirtualExpansion expansion)
            {
                foreach (var key in expansion.ListenerDefaults.Keys)
                    ListenerDefaults.Remove(key);
                foreach (var key in expansion.Values.Keys)
                    Values.Remove(key);
                foreach (var key in expansion.Ownership.Keys)
                    Ownership.Remove(key);
                foreach (var key in expansion.ClassChildren.Keys)
                    ClassChildren.Remove(key);
                foreach (var key in expansion.Placements.Keys)
                    Placements.Remove(key);
            }
        }

        private sealed class PreparedVirtualExpansion : ExpansionRows
        {
            internal ObjectMemberValue Root;
            internal readonly Dictionary<string, NeoValueOwnership> ClassParentOwnership = new();
            internal Dictionary<string, NeoValueOwnership>? MoveScopes;
            internal HashSet<string> Footprint = new(StringComparer.Ordinal);
            internal HashSet<string>? SavedValues;
            internal ConstructionSnapshot? Construction;
            internal readonly List<PreparedVirtualExpansion> Nested = new();
            internal List<string>? WorldDefaults;
            internal NestedReplayBoundary? Boundary;
            internal bool HasIndependentRoot;
            internal bool IdentitySensitive;

            // The ownership a root expansion replayed under.
            internal NeoValueOwnership RootOwnership;

            internal PreparedVirtualExpansion(ObjectMemberValue root) => Root = root;

            // Installation publishes the footprint itself, but only the
            // contents of the tables. Keep the tables and leave their entries
            // and the footprint with the installed root.
            internal void ReleaseInstalledState()
            {
                Root = null!;
                Footprint = new(StringComparer.Ordinal);
                Values.Clear();
                Ownership.Clear();
                ClassChildren.Clear();
                ClassParentOwnership.Clear();
                MoveScopes?.Clear();
                ListenerDefaults.Clear();
                Placements.Clear();
                Nested.Clear();
                WorldDefaults?.Clear();
                SavedValues = null;
                Construction = null;
                Boundary = null;
                HasIndependentRoot = false;
                IdentitySensitive = false;
            }

            internal void Reserve(int indexedCount)
            {
                // Every child can have a placement, but a stored link often
                // answers for the row itself. Reserve rows for sparse graphs.
                if (indexedCount > 3)
                    Footprint.EnsureCapacity(indexedCount);
                if (indexedCount > 4)
                {
                    Placements.EnsureCapacity(indexedCount - 1);
                    if (Root.value is { Count: 0 })
                    {
                        Values.EnsureCapacity(indexedCount - 1);
                        Ownership.EnsureCapacity(indexedCount - 1);
                    }
                }
            }

            internal void TrackPlacement(string parentId, string childId, Member member, NeoValueOwnership ownership, NeoValueOwnership parentOwnership, string path, string? schemaKey = null, VirtualExpansionNode? node = null)
            {
                var address = Placements.TryGetValue(childId, out var previous) ? previous.address : new VirtualAddress();
                address.rootId = Root.id;
                address.identity = childId == node?.virtualId ? node.identity : null;
                address.identityScope = childId == node?.virtualId ? node.identityScope : null;
                address.path = path;
                address.parentValueId = parentId;
                address.schemaKey = schemaKey;
                address.member = member;
                Placements[childId] = new VirtualClassPlacement(address, ownership, parentOwnership);
            }
        }

        /// <summary>Each replayed row's parent row and that parent's member, by row id.</summary>
        private static Dictionary<string, (string ParentId, Member ParentMember)> ReplayParents(
            VirtualExpansionNode graph, string rootId, Member rootMember)
        {
            var parents = new Dictionary<string, (string ParentId, Member ParentMember)>(StringComparer.Ordinal);
            var pending = new Stack<VirtualExpansionNode>();
            pending.Push(graph);
            while (pending.Count > 0)
            {
                VirtualExpansionNode node = pending.Pop();
                if (!node.HasChildren)
                    continue;
                string nodeId = node.effectiveId ?? node.virtualId;
                Member nodeMember = nodeId == rootId ? rootMember : node.member;
                foreach (VirtualExpansionNode child in node.classChildren.Values)
                    AddChild(child);
                foreach (VirtualExpansionNode child in node.listChildren)
                    AddChild(child);
                foreach (VirtualExpansionNode child in node.dictionaryChildren.Values)
                    AddChild(child);
                if (node.comparerChild is not null)
                    AddChild(node.comparerChild);

                void AddChild(VirtualExpansionNode child)
                {
                    parents[child.effectiveId ?? child.virtualId] = (nodeId, nodeMember);
                    pending.Push(child);
                }
            }
            return parents;
        }

        private void InstallVirtualExpansion(PreparedVirtualExpansion expansion, bool includeNested = true,
            HashSet<(NeoValueOwnership ownership, string valueId)>? changed = null, bool retainLinks = false, bool fresh = false, bool planned = false)
        {
            string rootId = expansion.Root.id;
            if (expansion.IdentitySensitive)
                identitySensitiveExpansionRoots.Add(rootId);
            if (!fresh && (planned ? NeedsRendererRows : KeepsDepartedRows))
            {
                foreach (var pair in expansion.Values)
                    NoteDeparture(pair.Key, RowLayer.Virtual, pair.Value);
            }
            // Every row and placement below belongs to this root, so its sets
            // are found once rather than once per id.
            HashSet<string>? valueIds = null;
            foreach (var pair in expansion.Values)
            {
                valueIds ??= VirtualValueIds(rootId, expansion.Values.Count);
                valueIds.Add(pair.Key);
                NeoValueOwnership ownership = expansion.Ownership[pair.Key];
                // The candidate diff compared values independently of their
                // partition. A partition change only needs a new row pointer.
                if (changed is not null && pair.Value is not (ObjectMemberValue or ArrayMemberValue)
                    && pair.Value.containerId is null && !changed.Contains((ownership, pair.Key))
                    && VirtualRow(pair.Key, out var previous))
                {
                    if (previous.mapKey != pair.Value.mapKey)
                    {
                        SetVirtualValue(pair.Key, pair.Value, ownership);
                        SyncVirtualValueNode(pair.Key, pair.Value, ownership);
                    }
                    continue;
                }
                System.Diagnostics.Debug.Assert(!fresh || sharedEvaluationContext == null
                    || !NSGetterEvaluator.HasScriptView(sharedEvaluationContext, pair.Key));
                SetVirtualValue(pair.Key, pair.Value, ownership, noScriptViews: true);
                // New script allocations have no prior ids. Their constructors
                // use a private replay context, outside the shared view cache.
                if (!fresh)
                    EvictSharedEvaluationRow(pair.Key);
                InvalidateListenerOwner(ownership, pair.Key);
                NoteEffectRowChange(ownership, pair.Key, pair.Value);

                SyncVirtualValueNode(pair.Key, pair.Value, ownership);
                if (!string.IsNullOrEmpty(pair.Value.containerId))
                    AddMembership(virtualEntriesByContainer, virtualContainerByRow, pair.Key, pair.Value.containerId!);
            }
            InstallVirtualLinks(expansion, retainLinks);
            if (expansion.Boundary is not null)
                InstallNestedReplayBoundary(expansion.Boundary);
            InstallListenerDefaults(expansion);
            if (includeNested)
                foreach (var nested in expansion.Nested)
                    InstallVirtualExpansion(nested);
            InstallConstructionSnapshot(rootId, expansion.Construction);
            InstallSavedValues(expansion);
        }

        private void InstallVirtualLinks(PreparedVirtualExpansion expansion, bool retainLinks = false)
        {
            string rootId = expansion.Root.id;
            HashSet<string>? childIds = null;
            foreach (var pair in expansion.ClassChildren)
            {
                NeoValueOwnership parentOwnership = expansion.ClassParentOwnership[pair.Key];
                TrackVirtualClassParent(rootId, pair.Key, parentOwnership);
                if (retainLinks && virtualClassChildren.TryGetValue(pair.Key, out var held)
                    && SameChildren(held, pair.Value))
                    continue;
                ForgetChildLinks(pair.Key);
                virtualClassChildren[pair.Key] = pair.Value;
                InvalidateListenerOwner(parentOwnership, pair.Key);
            }
            foreach (var pair in expansion.Placements)
            {
                // Partitioning has finished. The prepared placement is final.
                if (pair.Value.rootId == rootId)
                {
                    PlaceVirtualClassChild(pair.Key, pair.Value);
                    childIds ??= VirtualClassChildIds(rootId, expansion.Placements.Count);
                    childIds.Add(pair.Key);
                }
                else
                    TrackVirtualClassPlacement(rootId, pair.Value.parentValueId, pair.Key, pair.Value.member, pair.Value.ownership, pair.Value.parentOwnership, pair.Value.path, pair.Value.schemaKey, pair.Value.identity, pair.Value.identityScope);
                // An authored row at a writable root's virtual id is that root's
                // materialized spine, which the authored walk's links don't reach.
                if (pair.Value.ownership != NeoValueOwnership.Asset
                    && data.values.ContainsKey(pair.Key)
                    && authoredOwnership.TryAdd(pair.Key, pair.Value.ownership))
                {
                    authoredOwnershipEpoch++;
                }
            }
            InstallVirtualFootprint(rootId, expansion.Footprint);
        }

        private void OverlaySparseInstance(
            PreparedVirtualExpansion expansion,
            VirtualExpansionNode node,
            string? materializedId,
            NeoValueOwnership ownership,
            ObjectMemberValue instanceRoot)
        {
            node.effectiveOwnership = ownership;
            // Removed fields are intentionally absent, not missing defaults.
            // Do not recreate their virtual descendants or keep them reachable.
            if (TryGetWritableValue(ownership, materializedId ?? node.virtualId, out MemberValue? storedRow)
                && storedRow.IsRemoved)
                return;
            MemberValue? materialized = null;
            if (materializedId is not null)
                TryGetReplayOverlay(ownership, materializedId, out materialized);
            // Sparse class spines are stored at their deterministic virtual
            // ids without requiring every ancestor body to point at them.
            // Probe that stable id before treating the whole subtree as
            // virtual; otherwise a stored empty Class row hides all deeper
            // virtual links and truncates web-authored overrides in Unity.
            if (materialized is null
                && materializedId != node.virtualId)
            {
                // Without a materialized id the probe above already read this id.
                if (materializedId is not null
                    && TryGetWritableValue(ownership, node.virtualId, out MemberValue? fallbackRow)
                    && fallbackRow.IsRemoved)
                    return;
                TryGetReplayOverlay(ownership, node.virtualId, out materialized);
            }
            if (materialized is null)
            {
                // A materialized nested instance can retain default-child edges
                // from its outer constructor namespace. Recreate the default at
                // the persisted edge's identity so that reference stays valid.
                if (materializedId is not null && IsVirtualInstanceRoot(instanceRoot))
                    node.virtualId = materializedId;
                IndexVirtualSubtree(expansion, node, instanceRoot, ownership);
                return;
            }
            node.effectiveId = materialized.id;
            if (node.parent is not null)
                expansion.TrackPlacement(node.parent.effectiveId!, node.effectiveId, node.member, ownership, node.parent.effectiveOwnership, node.path, node.schemaKey, node);
            if (materialized.id != instanceRoot.id
                && materialized is ObjectMemberValue nestedRoot
                && IsVirtualInstanceRoot(nestedRoot)
                && !IsMaterializedSpine(nestedRoot, node))
            {
                node.independentRoot = nestedRoot;
                expansion.HasIndependentRoot = true;
                // A nested construction owns its own UUID namespace and is
                // replayed independently. Do not retain an unreachable copy
                // of its virtual remainder in the outer root's namespace.
                return;
            }
            string effectiveId = materialized?.id ?? node.virtualId;
            expansion.Footprint.Add(effectiveId);
            // P130 §4. Keep the construction answer beneath the stored row,
            // as a write after load does, so removing the override reveals the
            // materialized value instead of replaying the constructor. An
            // authored row already answers there, and its entries keep their ids.
            if (effectiveId == node.virtualId && effectiveId != instanceRoot.id && !data.values.ContainsKey(effectiveId))
            {
                expansion.Values[effectiveId] = RewriteVirtualRow(node, instanceRoot);
                expansion.Ownership[effectiveId] = ownership;
            }

            if (node.comparerChild is { } comparerChild
                && (materialized is null || OwnedComparerValueId(materialized) == comparerChild.virtualId
                    || OwnedComparerValueId(materialized) == comparerChild.row.id))
                OverlaySparseInstance(expansion, comparerChild,
                    OwnedComparerValueId(materialized ?? node.row) == comparerChild.virtualId ? comparerChild.virtualId : null,
                    ownership, instanceRoot);

            if (node.payloadMember is ClassMember)
            {
                Dictionary<string, string>? stored =
                    (materialized as ObjectMemberValue)?.value;
                foreach (var pair in node.classChildren)
                {
                    string? childMaterializedId = null;
                    if (stored is not null)
                        stored.TryGetValue(pair.Key, out childMaterializedId);
                    NeoValueOwnership childOwnership =
                        ChildOwnership(pair.Value.member, ownership);
                    if (childMaterializedId is null)
                    {
                        if (!expansion.ClassChildren.TryGetValue(
                                effectiveId,
                                out Dictionary<string, string>? links))
                        {
                            int capacity = stored is null or { Count: 0 } ? node.classChildren.Count : 0;
                            links = new Dictionary<string, string>(capacity, StringComparer.Ordinal);
                            expansion.ClassChildren[effectiveId] = links;
                            expansion.ClassParentOwnership[effectiveId] = ownership;
                        }
                        links[pair.Key] = pair.Value.virtualId;
                        if (pair.Value.member is not null)
                        {
                            expansion.TrackPlacement(
                                effectiveId,
                                pair.Value.virtualId,
                                pair.Value.member,
                                childOwnership,
                                ownership,
                                pair.Value.path,
                                pair.Key, pair.Value);
                        }
                    }
                    // Ownership switches at declared member boundaries: a
                    // Save-storage member's pins live in the SAVE store, and
                    // probing (and stamping) them under the root's Asset
                    // ownership hid materialized save overrides and starved
                    // the save sweep's virtual seeds.
                    OverlaySparseInstance(
                        expansion,
                        pair.Value,
                        childMaterializedId,
                        childOwnership,
                        instanceRoot);
                }
                return;
            }

            if (node.payloadMember is ListMember orderedList && !IsUnorderedList(orderedList)
                && (materialized is null || materialized.id == node.virtualId))
            {
                // Sparse lists retain their virtual entry identities after removals
                // and insertions. Replaying by index would apply another entry's defaults.
                string[]? stored = (materialized as ArrayMemberValue)?.value;
                var membership = stored is null ? null : new HashSet<string>(stored, StringComparer.Ordinal);
                HashSet<string>? constructed = null;
                for (int index = 0; index < node.listChildren.Count; index++)
                {
                    VirtualExpansionNode child = node.listChildren[index];
                    if (membership is null || membership.Contains(child.virtualId))
                        OverlaySparseInstance(expansion, child, membership is null ? null : child.virtualId, ownership, instanceRoot);
                    else if (index < stored!.Length && ReplacesConstructedEntry(stored[index]))
                        OverlaySparseInstance(expansion, child, stored[index], ownership, instanceRoot);
                }
                return;

                // An instance with its own recipe that took a constructed
                // entry's place answers for it, as in a materialized list.
                bool ReplacesConstructedEntry(string storedId)
                {
                    if (constructed is null)
                    {
                        constructed = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var entry in node.listChildren)
                            constructed.Add(entry.virtualId);
                    }
                    return !constructed.Contains(storedId)
                        && TryGetReplayOverlay(ownership, storedId, out MemberValue? replacement)
                        && replacement is ObjectMemberValue replacementRoot
                        && IsVirtualInstanceRoot(replacementRoot);
                }
            }
            // Fully materialized constructor lists have fresh row IDs. Their
            // authored child overrides still correspond by constructor position.
            if (node.payloadMember is TupleMember || node.payloadMember is ListMember list && !IsUnorderedList(list))
            {
                string[]? stored = (materialized as ArrayMemberValue)?.value;
                // A stored list has complete membership.
                int count = stored is null ? node.listChildren.Count : Math.Min(stored.Length, node.listChildren.Count);
                for (int index = 0; index < count; index++)
                {
                    OverlaySparseInstance(
                        expansion,
                        node.listChildren[index],
                        stored?[index],
                        ownership,
                        instanceRoot);
                }
                return;
            }
            if (node.payloadMember is ListMember unorderedList
                && IsUnorderedList(unorderedList))
            {
                var materializedBySource = new Dictionary<string, Queue<string>>(
                    StringComparer.Ordinal);
                foreach (string entryId in GetUnorderedListEntryIds(effectiveId))
                {
                    MemberValue? entry = ResolveValueRow(entryId);
                    if (string.IsNullOrEmpty(entry?.sourceValueId))
                        continue;
                    if (!materializedBySource.TryGetValue(
                            entry!.sourceValueId!,
                            out Queue<string>? matches))
                    {
                        matches = new Queue<string>();
                        materializedBySource[entry.sourceValueId!] = matches;
                    }
                    matches.Enqueue(entry.id);
                }
                // A stored list row has complete membership, unless it was saved at
                // the replayed id: that one still inherits virtual default entries.
                bool replacesDefault = effectiveId != node.virtualId || data.values.ContainsKey(effectiveId);
                foreach (VirtualExpansionNode child in node.listChildren)
                {
                    string? childMaterializedId = null;
                    if (!string.IsNullOrEmpty(child.row.sourceValueId)
                        && materializedBySource.TryGetValue(
                            child.row.sourceValueId!,
                            out Queue<string>? matches)
                        && matches.Count > 0)
                    {
                        childMaterializedId = matches.Dequeue();
                    }
                    // A write under a nested instance stores it at its
                    // deterministic id, with no source id to match above.
                    // Probe that stable id before minting the entry again, or
                    // this root claims a second copy of a stored row.
                    if (childMaterializedId is null
                        && IsNestedInstanceNode(child)
                        && TryGetReplayOverlay(ownership, child.virtualId, out _))
                    {
                        childMaterializedId = child.virtualId;
                    }
                    if (childMaterializedId is null)
                    {
                        if (replacesDefault)
                            continue;
                        IndexVirtualSubtree(
                            expansion,
                            child,
                            instanceRoot,
                            ownership,
                            effectiveId);
                    }
                    else
                    {
                        OverlaySparseInstance(
                            expansion,
                            child,
                            childMaterializedId,
                            ownership,
                            instanceRoot);
                    }
                }
                return;
            }
            if (node.payloadMember is DictionaryMember)
            {
                Dictionary<string, string>? stored =
                    (materialized as ObjectMemberValue)?.value;
                if (node.listChildren.Count != 0)
                {
                    // A sparse write keeps the key's virtual id even if another
                    // entry was removed. Fully materialized copies have fresh ids.
                    if (stored is null)
                        return;
                    if (effectiveId == node.virtualId)
                    {
                        for (int i = 0; i < node.listChildren.Count; i += 2)
                        {
                            VirtualExpansionNode key = node.listChildren[i];
                            if (!stored.TryGetValue(key.virtualId, out string? entryId))
                                continue;
                            OverlaySparseInstance(expansion, key, key.virtualId, ownership, instanceRoot);
                            OverlaySparseInstance(expansion, node.listChildren[i + 1], entryId, ownership, instanceRoot);
                        }
                    }
                    else
                    {
                        int i = 0;
                        foreach (var pair in stored)
                        {
                            if (i >= node.listChildren.Count)
                                break;
                            OverlaySparseInstance(expansion, node.listChildren[i++], pair.Key, ownership, instanceRoot);
                            OverlaySparseInstance(expansion, node.listChildren[i++], pair.Value, ownership, instanceRoot);
                        }
                    }
                    return;
                }
                foreach (var pair in node.dictionaryChildren)
                {
                    string? childMaterializedId = null;
                    if (stored is not null)
                        stored.TryGetValue(pair.Key, out childMaterializedId);
                    OverlaySparseInstance(
                        expansion,
                        pair.Value,
                        childMaterializedId,
                        ownership,
                        instanceRoot);
                }
            }
        }

        private void IndexVirtualSubtree(
            PreparedVirtualExpansion expansion,
            VirtualExpansionNode node,
            ObjectMemberValue instanceRoot,
            NeoValueOwnership ownership,
            string? unorderedContainerId = null)
        {
            node.effectiveId = node.virtualId;
            node.effectiveOwnership = ownership;
            // Collection entries need their closed placement just as class
            // fields do, including when a candidate replay hides the old graph.
            if (node.parent is not null)
                expansion.TrackPlacement(node.parent.effectiveId!, node.virtualId, node.member, ownership, node.parent.effectiveOwnership, node.path, node.schemaKey, node);
            expansion.Footprint.Add(node.virtualId);
            MemberValue virtualRow = RewriteVirtualRow(node, instanceRoot);
            if (unorderedContainerId is not null)
                virtualRow.containerId = unorderedContainerId;
            expansion.Values[node.virtualId] = virtualRow;
            expansion.Ownership[node.virtualId] = ownership;
            if (!node.HasChildren)
                return;
            foreach (VirtualExpansionNode child in node.classChildren.Values)
            {
                // Ownership switches at declared member boundaries, exactly as
                // the reachability walk's own edge filter does: a Save-storage
                // member under an Asset root owns a SAVE slot, and stamping it
                // Asset made the save sweep skip the very expansion ids its
                // pins materialize under (an Outpost's OutpostSaveData after
                // the collapse virtualized the key).
                NeoValueOwnership childOwnership =
                    ChildOwnership(child.member, ownership);
                // A nested overlay can stop at a removed row. Every other
                // child records this placement on entry to IndexVirtualSubtree.
                if (child.member is not null && IsNestedInstanceNode(child))
                {
                    expansion.TrackPlacement(
                        node.virtualId,
                        child.virtualId,
                        child.member,
                        childOwnership,
                        ownership,
                        child.path,
                        child.schemaKey, child);
                }
                IndexVirtualChild(expansion, child, instanceRoot, childOwnership);
            }
            foreach (VirtualExpansionNode child in node.listChildren)
                IndexVirtualChild(expansion, child, instanceRoot, ownership);
            foreach (VirtualExpansionNode child in node.dictionaryChildren.Values)
                IndexVirtualChild(expansion, child, instanceRoot, ownership);
            if (node.comparerChild is not null)
                IndexVirtualChild(expansion, node.comparerChild, instanceRoot, ownership);
        }

        /// <summary>
        /// A write under a nested instance stores that instance at its
        /// deterministic id while the virtual rows above it stay virtual:
        /// the entry object under a still-virtual Children list. Reads see
        /// the stored row at any depth, so the index must probe for it
        /// before minting the subtree, or this root claims a second copy of
        /// the stored row and the two disagree about who answers its omitted
        /// members.
        /// </summary>
        private void IndexVirtualChild(
            PreparedVirtualExpansion expansion,
            VirtualExpansionNode child,
            ObjectMemberValue instanceRoot,
            NeoValueOwnership ownership)
        {
            if (IsNestedInstanceNode(child))
                OverlaySparseInstance(expansion, child, null, ownership, instanceRoot);
            else
                IndexVirtualSubtree(expansion, child, instanceRoot, ownership);
        }

        private static bool IsNestedInstanceNode(VirtualExpansionNode node)
            => node.row is ObjectMemberValue row && IsVirtualInstanceRoot(row);

        /// <summary>
        /// P75 §3.1: materializing a value writes a real row under the id its
        /// virtual copy had. A write under this expansion's copy of a nested
        /// construction therefore stores that copy at the id this expansion
        /// minted, carrying the construction stamp its replay row had. It is a
        /// spine of this graph, not a separate root: its omitted members,
        /// call-site initializers included, and whatever this root's variant
        /// applied to it, resolve here. Only a variant selected on the nested
        /// value itself gives it a recipe of its own; a new construction
        /// assigned into the slot keeps its own id, so it never lands here.
        /// An authored row that names another class at this id is a fresh
        /// construction of that class (P113 §4.2), so it isn't a spine either.
        /// </summary>
        private bool IsMaterializedSpine(ObjectMemberValue stored, VirtualExpansionNode node)
        {
            // An argument is its own construction, even at the id its place derives.
            if (node.row.sourceValueId == stored.id || node.row.id == stored.id)
                return false;
            if (stored.id != node.virtualId || !SameClass(stored, node) || !SameVariantSelection(stored, node.row))
                return false;
            if ((stored.constructorArgs?.Count ?? 0) == 0 && (node.row.constructorArgs?.Count ?? 0) == 0)
                return stored.instanceConstructorId == node.row.instanceConstructorId;
            var replayed = RewriteVirtualRow(node, stored);
            if (stored.instanceConstructorId != replayed.instanceConstructorId)
                return false;
            if (NeoSemanticJson.MapsEqual(stored.constructorArgs, replayed.constructorArgs))
                return true;
            // Each replay makes its own argument rows and drops them. A recipe
            // that names a dropped row was written by an earlier replay of this
            // place. A construction of its own keeps its arguments.
            foreach (var argument in EnumerateTypedConstructorReferences(stored, node.effectiveOwnership))
                if (!TryGetValue(argument.id, out MemberValue? _))
                    return true;
            return false;
        }

        private static bool SameClass(ObjectMemberValue stored, VirtualExpansionNode node)
        {
            if (node.member is not ClassMember slot)
                return true;
            return slot.RowClassId(stored.classId) == slot.RowClassId(node.row.classId);
        }

        /// <summary>
        /// P75 §6 — whether <paramref name="valueId"/> lies inside another
        /// root's expansion, as a virtual row or a materialized spine. Its
        /// construction is that root's, so a variant applies to it in place.
        /// </summary>
        internal bool IsInsideAnotherExpansion(string valueId)
            => TryFootprintRoot(valueId, out string? owner) && owner != valueId;

        private static bool SameVariantSelection(MemberValue left, MemberValue right)
            => left.instanceVariantId == right.instanceVariantId
                && left.instanceVariantRowValueId == right.instanceVariantRowValueId
                && left.instanceAppliedVariantId == right.instanceAppliedVariantId
                && left.instanceAppliedVariantRowValueId == right.instanceAppliedVariantRowValueId;

        /// <summary>
        /// The reachability edges the virtual index owns for one already
        /// reachable value: the sparse-spine schema-key links hanging off it,
        /// and — when it is an instance root — every id inside its expansion.
        /// A row materialized at one of those ids is a user override of an
        /// omitted member and is reachable exactly because its root is.
        /// </summary>
        private IEnumerable<string> EnumerateVirtualReachableChildIds(
            NeoValueOwnership ownership,
            string valueId)
        {
            foreach (var link in EnumerateVirtualReachableChildLinks(
                ownership,
                valueId))
            {
                yield return link.valueId;
            }
        }

        private IEnumerable<(string valueId, Member? member)>
            EnumerateVirtualReachableChildLinks(
                NeoValueOwnership ownership,
                string valueId)
        {
            if (TryGetOverlaidValue(ownership, valueId, out ObjectMemberValue? current)
                && current.value is null)
                yield break;
            if (TryResolveVirtualClassChildren(
                    valueId,
                    out Dictionary<string, string>? links))
            {
                // The parent's class types each link edge: a virtual-linked
                // child sits at a v5 id no raw body names, so member
                // inference by raw parents cannot recover it downstream.
                string? parentClassId = null;
                if ((data.values.TryGetValue(valueId, out MemberValue? parent)
                        || saveData.values.TryGetValue(valueId, out parent)
                        || userSource.userData.values.TryGetValue(valueId, out parent)
                        || sessionData.values.TryGetValue(valueId, out parent)
                        || TryResolveVirtualValue(valueId, out parent))
                    && parent is ObjectMemberValue parentObject)
                {
                    parentClassId = parentObject.classId;
                }
                foreach (var pair in links)
                {
                    if (CandidateSeversVirtualId(pair.Value, valueId))
                        continue;
                    Member? linkMember = null;
                    if (parentClassId is not null)
                    {
                        try
                        {
                            foreach (MergedSchemaEntry entry
                                in ResolveInstanceSurfaceSchema(parentClassId))
                            {
                                if (entry.schemaKey != pair.Key)
                                    continue;
                                TryGetMember(entry.memberId, out linkMember);
                                break;
                            }
                        }
                        catch (CircularInheritanceError)
                        {
                            linkMember = null;
                        }
                    }
                    yield return (pair.Value, linkMember);
                }
            }
            if (!virtualValueIdsByRoot.TryGetValue(
                    valueId,
                    out HashSet<string>? expansionIds))
            {
                yield break;
            }
            foreach (string expansionId in expansionIds)
            {
                if (CandidateSeversVirtualId(expansionId, valueId))
                    continue;
                // The expansion is indexed under the root's own ownership;
                // a differently-owned id belongs to another store's sweep.
                if (TryResolveVirtualOwnership(
                        expansionId,
                        out NeoValueOwnership expansionOwnership)
                    && expansionOwnership != ownership)
                {
                    continue;
                }
                yield return (expansionId, null);
            }
        }

        /// <summary>
        /// Whether the candidate plan unlinks <paramref name="valueId"/>, or
        /// an ancestor below <paramref name="rootId"/>, from that root's
        /// expansion. The committed expansion still links a replaced child
        /// until the write installs, which would keep its overrides alive.
        /// </summary>
        private bool CandidateSeversVirtualId(string valueId, string rootId)
        {
            if (candidateReadPlan is null)
                return false;
            var state = (candidateReadPlan, candidateReadPlan.Version, virtualPlacementsVersion, WriteRevision, userSource.WriteRevision);
            if (!severedVirtualIdsState.Equals(state))
            {
                severedVirtualIdsState = state;
                severedVirtualIds.Clear();
            }
            // Ids an expansion enumerates share ancestors, so each one is
            // walked once: every id on the walk shares its answer.
            int start = severedVirtualIdsPath.Count;
            bool severed = false;
            string id = valueId;
            while (id != rootId && TryCommittedPlacement(id, out VirtualClassPlacement placement))
            {
                if (severedVirtualIds.TryGetValue((id, rootId), out severed))
                    break;
                severedVirtualIdsPath.Add(id);
                if (!CandidateRetainsVirtualParent(id, placement))
                {
                    severed = true;
                    break;
                }
                id = placement.parentValueId;
            }
            for (int i = start; i < severedVirtualIdsPath.Count; i++)
                severedVirtualIds[(severedVirtualIdsPath[i], rootId)] = severed;
            severedVirtualIdsPath.RemoveRange(start, severedVirtualIdsPath.Count - start);
            return severed;
        }

        // CandidateSeversVirtualId's answers, valid while the plan, its
        // version, the placements, and the stores they resolve against hold.
        private readonly Dictionary<(string valueId, string rootId), bool> severedVirtualIds = new();
        private (NeoWritePlan? plan, int version, int placements, long own, long user) severedVirtualIdsState;
        private readonly List<string> severedVirtualIdsPath = new();
        private int virtualPlacementsVersion;

        /// <summary>
        /// Virtual storage boundaries are independent writable roots: a slot
        /// a sparse expansion places under a parent another store owns. The
        /// slot is a root whether it is still virtual or a write materialized
        /// it at its deterministic id, since no stored body links either.
        /// Ordinary descendants remain reachable only through their owning
        /// graph.
        /// </summary>
        private IEnumerable<(string valueId, Member member)> VirtualStorageBoundaries(
            NeoValueOwnership ownership)
        {
            // A candidate replay can re-place a committed slot, so only its
            // own placement settles the ownership filter.
            foreach (string id in PlacedVirtualIds())
                if ((candidateReplay is not null || rowIndex[id].placement!.Value.ownership == ownership)
                    && IsVirtualStorageBoundary(id, ownership, out var placement))
                    yield return (id, placement.member);
            if (candidateReplay is null)
                yield break;
            foreach (var pair in candidateReplay.Placements)
                if (pair.Value.ownership == ownership
                    && !TryCommittedPlacement(pair.Key, out _)
                    && IsVirtualStorageBoundary(pair.Key, ownership, out var placement))
                    yield return (pair.Key, placement.member);
        }

        private bool IsVirtualStorageBoundary(
            string id,
            NeoValueOwnership ownership,
            out VirtualClassPlacement placement)
        {
            return TryResolveVirtualPlacement(id, out placement)
                && placement.ownership == ownership
                && TryGetValueOwnership(placement.parentValueId, out NeoValueOwnership parentOwnership)
                && parentOwnership != ownership;
        }

        private void TrackVirtualValue(string rootId, string valueId, int capacity = 0) =>
            VirtualValueIds(rootId, capacity).Add(valueId);

        private HashSet<string> VirtualValueIds(string rootId, int capacity)
        {
            if (!virtualValueIdsByRoot.TryGetValue(rootId, out HashSet<string>? ids))
            {
                ids = new HashSet<string>(capacity, StringComparer.Ordinal);
                virtualValueIdsByRoot[rootId] = ids;
            }
            return ids;
        }

        private void TrackVirtualClassParent(string rootId, string parentId, NeoValueOwnership ownership)
        {
            if (!virtualClassParentIdsByRoot.TryGetValue(rootId, out var parents))
                virtualClassParentIdsByRoot[rootId] = parents = new(StringComparer.Ordinal);
            parents[parentId] = ownership;
        }

        private void TrackVirtualClassPlacement(
            string rootId,
            string parentValueId,
            string childValueId,
            Member member,
            NeoValueOwnership ownership,
            NeoValueOwnership parentOwnership,
            string path,
            string? schemaKey, string? identity = null, IdentityScope? identityScope = null)
        {
            InstallVirtualClassPlacement(childValueId, new VirtualClassPlacement(new VirtualAddress
            {
                rootId = rootId,
                identity = identity,
                identityScope = identityScope,
                path = path,
                parentValueId = parentValueId,
                schemaKey = schemaKey,
                member = member,
            }, ownership, parentOwnership), 0);
        }

        private void InstallVirtualClassPlacement(string childValueId, VirtualClassPlacement placement, int capacity)
        {
            PlaceVirtualClassChild(childValueId, placement);
            VirtualClassChildIds(placement.rootId, capacity).Add(childValueId);
        }

        private void PlaceVirtualClassChild(string childValueId, VirtualClassPlacement placement)
        {
            Member member = placement.member;
            rowIndex.TryGetValue(childValueId, out var slot);
            if (slot.placement is { } previousPlacement)
            {
                if (SamePlacement(previousPlacement, placement))
                    return;
                if (previousPlacement.member.id == member.id)
                {
                    slot.placement = placement;
                    rowIndex[childValueId] = slot;
                    virtualPlacementsVersion++;
                    return;
                }
                RemoveVirtualLookupBinding(previousPlacement.member.id, childValueId);
            }
            if (indexVirtualBindings)
            {
                if (!virtualLookupBindingsByMember.TryGetValue(member.id, out var bindings))
                    virtualLookupBindingsByMember[member.id] = bindings = new(StringComparer.Ordinal);
                bindings.Add(childValueId);
            }
            virtualPlacementsVersion++;
            slot.placement = placement;
            rowIndex[childValueId] = slot;
        }

        private HashSet<string> VirtualClassChildIds(string rootId, int capacity)
        {
            if (!virtualClassChildIdsByRoot.TryGetValue(
                    rootId,
                    out HashSet<string>? ids))
            {
                ids = new HashSet<string>(capacity, StringComparer.Ordinal);
                virtualClassChildIdsByRoot[rootId] = ids;
            }
            return ids;
        }

        private void InstallVirtualFootprint(string rootId, HashSet<string> footprint)
        {
            if (footprint.Count == 0)
                return;
            // A finished expansion can publish its set directly. Merge into a
            // fresh set when the root already has a footprint.
            HashSet<string>? merged = null;
            if (!virtualFootprintByRoot.TryAdd(rootId, footprint))
            {
                var previous = virtualFootprintByRoot[rootId];
                merged = new HashSet<string>(previous.Count, StringComparer.Ordinal);
                merged.UnionWith(previous);
                virtualFootprintByRoot[rootId] = merged;
            }
            ForgetPins(rootId);
            // Shared descendants don't necessarily report their future
            // writes to this root. Keep the full walk for those footprints.
            virtualValueIdsByRoot.TryGetValue(rootId, out var owned);
            var pins = merged == null && footprint.Count >= 8 && footprint.Contains(rootId)
                && owned != null && owned.Count + 1 == footprint.Count ? RentIdSet() : null;
            foreach (string valueId in footprint)
            {
                if (merged is not null && !merged.Add(valueId))
                    continue;
                // A nested root that already expanded keeps its own mapping.
                if (valueId == rootId || !virtualFootprintByRoot.ContainsKey(valueId))
                {
                    rowIndex.TryGetValue(valueId, out var slot);
                    if (slot.root is string prior && prior != rootId)
                        ForgetPins(prior);
                    slot.root = rootId;
                    rowIndex[valueId] = slot;
                    if (pins != null && valueId != rootId)
                    {
                        if (!owned!.Contains(valueId))
                        {
                            ReturnIdSet(pins);
                            pins = null;
                        }
                        else if (slot.indexed || saveData.values.ContainsKey(valueId) || sessionData.values.ContainsKey(valueId)
                            || sessionEntriesByContainer.ContainsKey(valueId))
                            pins.Add(valueId);
                    }
                }
                else if (pins != null)
                {
                    ReturnIdSet(pins);
                    pins = null;
                }
            }
            if (pins != null)
                footprintPins[rootId] = pins;
        }

        /// <summary>
        /// P130 §1. A materialized root never replays on writes, so an
        /// assignment that replaces one of its class rows leaves the old row
        /// in the expansion. The row lingers, as a released static default
        /// does, and reads refuse it while a row on its way to the root links
        /// something else in its place. Removing that row links it again.
        /// </summary>
        internal bool IsDetachedVirtualRow(string valueId)
        {
            string id = valueId;
            while (TryCommittedPlacement(id, out VirtualClassPlacement placement)
                && placement.rootId != id
                && !IsStoredAnywhere(id))
            {
                if (UnlinksChild(placement.parentValueId, placement.schemaKey, id))
                    return true;
                id = placement.parentValueId;
            }
            return false;
        }

        private bool IsStoredAnywhere(string id) =>
            sessionData.values.ContainsKey(id) || saveData.values.ContainsKey(id) || userSource.userData.values.ContainsKey(id);

        /// <summary>A sparse stored row inherits the children it doesn't name.</summary>
        private bool UnlinksChild(string parentId, string? schemaKey, string childId)
        {
            if (schemaKey is null || ResolveValueRow(parentId) is not ObjectMemberValue row)
                return false;
            if (row.value is not { } fields)
                return true;
            return fields.TryGetValue(schemaKey, out string? linked) && linked != childId;
        }

        private void ClearVirtualInstanceRoot(string rootId, PreparedVirtualExpansion? replacement = null, bool retainLinks = false, bool planned = false)
        {
            immutableCopies.Remove(rootId);
            replayedEmptyRoots.Remove(rootId);
            identitySensitiveExpansionRoots.Remove(rootId);
            constructionSnapshots.Remove(rootId);
            ClearListenerDefaults(rootId);
            ClearNestedReplayBoundary(rootId, planned);
            int retiredFields = 0;
            int retiredPlacements = 0;
            if (virtualValueIdsByRoot.TryGetValue(rootId, out HashSet<string>? valueIds))
            {
                bool invalidateEquality = replacement == null && NeoScript.NSGetterEvaluator.HasStoredEqualityIndexes(this);
                bool retain = planned ? NeedsRendererRows : KeepsDepartedRows;
                bool privateDefaults = replacement == null && !invalidateEquality && !indexVirtualBindings
                    && !Random.HasStoredInstances && listenerSlotsByOwner.Count == 0;
                if (retain && replacement != null)
                    foreach (string valueId in valueIds)
                        NoteDeparture(valueId, RowLayer.Virtual, replacement?.Values.GetValueOrDefault(valueId));
                foreach (string valueId in valueIds)
                {
                    RowSlot removed;
                    bool dropped = false;
                    if (replacement == null)
                    {
                        rowIndex.Remove(valueId, out removed);
                        if (removed.row != null)
                            dropped = RetireVirtualNode(valueId, in removed, retain);
                        // An untouched field retires along with its node and
                        // placement. Only observed fields have listeners to evict.
                        if (privateDefaults && dropped && removed.owner == NeoValueOwnership.Save
                            && removed.placedAtRoot && removed.root == rootId
                            && !removed.observed && removed.noScriptViews && removed.row is { containerId: null } and not ObjectMemberValue)
                        {
                            retiredFields++;
                            retiredPlacements++;
                            virtualPlacementsVersion++;
                            continue;
                        }
                        bool own = removed.root == rootId;
                        bool unlink = removed.placedAtRoot ? own : removed.PlacementRoot == rootId;
                        if (own)
                            retiredFields++;
                        if (unlink)
                        {
                            retiredPlacements++;
                            virtualPlacementsVersion++;
                            if (indexVirtualBindings)
                                RemoveVirtualLookupBinding(removed.placement!.Value.member.id, valueId);
                        }
                        if (!dropped && removed.node != null || !own && removed.root != null || !unlink && removed.Linked)
                        {
                            if (dropped)
                                removed.node = null;
                            if (unlink)
                                removed.placement = null;
                            if (own)
                                removed.root = null;
                            var linked = removed;
                            linked.row = null;
                            rowIndex.Add(valueId, linked);
                        }
                    }
                    else
                        rowIndex.TryGetValue(valueId, out removed);
                    NeoValueOwnership ownership = removed.owner;
                    if (Random.HasStoredInstances)
                        ForgetRandomInstance(valueId, ownership);
                    // Replacing a row in the same store updates its indexes once
                    // during installation. An absent row still departs normally.
                    if (replacement is not null && replacement.Ownership.TryGetValue(valueId, out var next)
                        && next == ownership && !virtualContainerByRow.ContainsKey(valueId))
                        continue;
                    if (listenerSlotsByOwner.Count != 0)
                        InvalidateListenerOwner(ownership, valueId);
                    if (replacement == null)
                    {
                        if (removed.observed || removed.row == null)
                            InvalidateGetterMemoForRow(valueId);
                        if (invalidateEquality)
                            NeoScript.NSGetterEvaluator.InvalidateStoredEquality(this, ownership, valueId);
                    }
                    if (replacement != null)
                    {
                        removed.row = null;
                        PutRowSlot(valueId, removed);
                    }
                    if (removed.row is null or ObjectMemberValue)
                        NoteEffectRowChange(ownership, valueId, null);
                    // A virtual Save row is visible only through Save. An asset
                    // can have a different cached view in every store.
                    if (replacement == null && ownership == NeoValueOwnership.Save && sharedEvaluationContext is { } shared)
                    {
                        // TrackAndUnwrap returns unboxed scalar payloads directly.
                        if (!removed.noScriptViews && (removed.row is not (NumberMemberValue or BoolMemberValue or StringMemberValue or NullMemberValue)
                            || removed.row.valueType != null))
                            NeoScript.NSGetterEvaluator.EvictCachedRow(shared, ownership, valueId);
                    }
                    else
                        EvictSharedEvaluationRow(valueId);
                    if (!dropped)
                        SyncVirtualValueNode(removed.node, null, default);
                    membershipSnapshots.Remove(valueId);
                    if (removed.row is not { containerId: null } && virtualContainerByRow.Count != 0 && virtualContainerByRow.Remove(valueId, out string? containerId))
                    {
                        if (virtualEntriesByContainer.TryGetValue(
                                containerId,
                                out HashSet<string>? entries))
                        {
                            ChangeMembership(containerId, valueId);
                            entries.Remove(valueId);
                            if (entries.Count == 0)
                                virtualEntriesByContainer.Remove(containerId);
                        }
                    }
                }
                if (retainLinks && replacement!.Values.Count != 0)
                    valueIds.Clear();
                else
                    virtualValueIdsByRoot.Remove(rootId);
            }
            if (virtualClassParentIdsByRoot.TryGetValue(
                    rootId,
                    out Dictionary<string, NeoValueOwnership>? parentIds))
            {
                foreach (var parent in parentIds)
                {
                    if (retainLinks && replacement!.ClassParentOwnership.GetValueOrDefault(parent.Key) == parent.Value
                        && replacement.ClassChildren.ContainsKey(parent.Key))
                        continue;
                    InvalidateListenerOwner(parent.Value, parent.Key);
                    virtualClassChildren.Remove(parent.Key);
                    ForgetChildLinks(parent.Key);
                }
                if (retainLinks && replacement!.ClassChildren.Count != 0)
                    parentIds.Clear();
                else
                    virtualClassParentIdsByRoot.Remove(rootId);
            }
            if (virtualClassChildIdsByRoot.TryGetValue(
                    rootId,
                    out HashSet<string>? childIds))
            {
                if (retiredPlacements != childIds.Count)
                    foreach (string childId in childIds)
                    {
                        if (replacement?.Placements.ContainsKey(childId) == true)
                            continue;
                        if (rowIndex.TryGetValue(childId, out var slot) && slot.TryPlacement(out var placement) && placement.rootId == rootId)
                        {
                            UnlinkPlacement(childId, placement);
                            slot.placement = null;
                            PutRowSlot(childId, slot);
                        }
                    }
                if (retainLinks && replacement!.Placements.Count != 0)
                    childIds.Clear();
                else
                    virtualClassChildIdsByRoot.Remove(rootId);
            }
            ForgetPins(rootId);
            if (virtualFootprintByRoot.Remove(rootId, out var footprint) && retiredFields != footprint.Count)
            {
                if (retiredFields + 1 == footprint.Count && footprint.Contains(rootId))
                    ClearOwner(rootId);
                else
                    foreach (var id in footprint)
                        ClearOwner(id);
            }

            void ClearOwner(string id)
            {
                if (retainLinks && replacement!.Footprint.Contains(id))
                    return;
                if (rowIndex.TryGetValue(id, out var slot) && slot.root == rootId)
                {
                    slot.root = null;
                    PutRowSlot(id, slot);
                }
            }
        }

        private void UnlinkPlacement(string id, VirtualClassPlacement placement)
        {
            virtualPlacementsVersion++;
            if (virtualLookupBindingsByMember.Count > 0)
                RemoveVirtualLookupBinding(placement.member.id, id);
        }

        private int replayPathCount;
        // Repeated class shapes share paths and positional names.
        // Always resolve binding views before looking up a position.
        private Dictionary<string, ReplayChildPaths>? replayChildPaths;
        private Dictionary<(string memberId, string path), string>? replayPositions;
        // Each surface entry's declaration, by position, for this batch.
        // Members don't change while it runs, so a class looks them up once.
        private Dictionary<IList<MergedSchemaEntry>, Member?[]>? replaySurfaceDeclarations;

        private Member?[]? SurfaceDeclarations(IList<MergedSchemaEntry> surface)
        {
            if (!InReplayBatch)
                return null;
            replaySurfaceDeclarations ??= new();
            if (!replaySurfaceDeclarations.TryGetValue(surface, out Member?[]? declarations))
                replaySurfaceDeclarations[surface] = declarations = new Member?[surface.Count];
            return declarations;
        }

        /// <summary>
        /// The cached paths under one parent path. Paths grow with depth, so
        /// hashing the parent once per row, not once per child, matters.
        /// </summary>
        private sealed class ReplayChildPaths
        {
            private readonly string parent;
            private Dictionary<string, ReplayChildPath>? byKey;
            private List<ReplayChildPath?>? byIndex;

            private readonly NeoClient client;

            internal ReplayChildPaths(NeoClient client, string parent)
            {
                this.client = client;
                this.parent = parent;
            }

            private ReplayChildPath Remember(string path)
            {
                client.replayPathCount++;
                return new ReplayChildPath(path);
            }

            internal ReplayChildPath Class(string key)
            {
                byKey ??= new();
                if (!byKey.TryGetValue(key, out ReplayChildPath? path))
                    byKey[key] = path = Remember(AppendVirtualPath(parent, "class", "schemaKey", key));
                return path;
            }

            internal ReplayChildPath Index(int index)
            {
                byIndex ??= new();
                while (byIndex.Count <= index)
                    byIndex.Add(null);
                return byIndex[index] ??= Remember(AppendVirtualPath(parent, "list", "index",
                    index.ToString(System.Globalization.CultureInfo.InvariantCulture), numericValue: true));
            }
        }

        /// <summary>One cached child path and the position name its member last gave it.</summary>
        private sealed class ReplayChildPath
        {
            internal readonly string Path;
            private string? memberId;
            private int start;
            private string? position;

            internal ReplayChildPath(string path) => Path = path;

            // Roots of different classes reuse the same paths under other
            // members, so the name is kept only for the member that made it.
            internal string Position(string stableMemberId, IdentityScope from)
            {
                if (position is null || memberId != stableMemberId || start != from.PathLength)
                {
                    memberId = stableMemberId;
                    start = from.PathLength;
                    position = PositionName(PositionPrefix, stableMemberId, Path, from);
                }
                return position;
            }
        }

        private ReplayChildPaths IndexedChildPaths(string parent)
        {
            replayChildPaths ??= new();
            if (!replayChildPaths.TryGetValue(parent, out ReplayChildPaths? paths))
            {
                replayPathCount++;
                replayChildPaths[parent] = paths = new ReplayChildPaths(this, parent);
            }
            return paths;
        }

        /// <summary>How a parent row holds a child.</summary>
        private enum ReplayEdge
        {
            /// <summary>A class field or an owned comparer.</summary>
            Field,
            /// <summary>An entry a string key names, which stays with it when others come or go.</summary>
            KeyedEntry,
            /// <summary>A list, tuple or typed-key entry, whose index moves when its siblings do.</summary>
            ListEntry,
        }

        /// <summary>
        /// The namespace a row's id derives in: its instance root's, or that of
        /// the nearest collection entry above it that names its own source.
        /// An entry owns the ids below it, so entries around it can come, go or
        /// move without changing which one names a class default first.
        /// Matches the web's <c>IVirtualIdentityScope</c>.
        /// </summary>
        internal sealed class IdentityScope
        {
            internal readonly string Id;
            /// <summary>The length of the path the scope starts at. Positions inside it are spelled from there.</summary>
            internal readonly int PathLength;
            internal readonly IdentityScope Root;
            /// <summary>The scope around the entry; null for the instance root.</summary>
            internal readonly IdentityScope? Outer;
            /// <summary>The entry's identity in <see cref="Outer"/>.</summary>
            internal readonly string? Identity;
            /// <summary>
            /// The path length of the nearest entry with no source of its own;
            /// zero when the scope has none. Every id below it is positional,
            /// so its rows never claim a source ahead of a row whose place is
            /// stable.
            /// </summary>
            internal readonly int PositionalLength;
            /// <summary>
            /// The scope is inside a copy of a constructor argument. A write to
            /// the argument changes what the copy's rows name, so its fields are
            /// named by their place and its entries never claim a bare source.
            /// </summary>
            internal readonly bool CopiesArgument;
            private IdentityScope? positional;

            internal IdentityScope(string instanceRootId)
            {
                Id = instanceRootId;
                PathLength = 1;
                Root = this;
            }

            /// <summary>The scope an entry of <paramref name="outer"/> opens.</summary>
            internal IdentityScope(IdentityScope outer, string identity, string id, int pathLength, bool copiesArgument)
            {
                Id = id;
                PathLength = pathLength;
                Root = outer.Root;
                Outer = outer;
                Identity = identity;
                CopiesArgument = copiesArgument;
                PositionalLength = copiesArgument ? pathLength : 0;
            }

            private IdentityScope(IdentityScope scope, int positionalLength, bool copiesArgument)
            {
                Id = scope.Id;
                PathLength = scope.PathLength;
                Root = scope.Root;
                Outer = scope.Outer;
                Identity = scope.Identity;
                PositionalLength = positionalLength;
                CopiesArgument = copiesArgument;
            }

            /// <summary>The scope of a row's children. A null identity is a row with no source.</summary>
            internal IdentityScope Child(bool isEntry, string? identity, string id, string path, bool copiesArgument)
            {
                bool entersArgument = copiesArgument && !CopiesArgument;
                if (!isEntry && !entersArgument)
                    return this;
                if (isEntry && identity is not null)
                    return new IdentityScope(this, identity, id, path.Length, copiesArgument);
                // Entries at one depth mostly share a length, and so a scope.
                if (positional?.PositionalLength != path.Length || positional.CopiesArgument != copiesArgument)
                    positional = new IdentityScope(this, path.Length, copiesArgument);
                return positional;
            }
        }

        private string PositionalIdentity(Member member, string path, ReplayChildPath? cached, IdentityScope scope)
        {
            string memberId = StablePositionMemberId(member.id);
            if (cached is not null)
                return cached.Position(memberId, scope);
            if (scope.Outer is not null)
                return PositionName(PositionPrefix, memberId, path, scope);
            replayPositions ??= new();
            if (!replayPositions.TryGetValue((memberId, path), out var identity))
            {
                replayPathCount++;
                replayPositions[(memberId, path)] = identity = PositionName(PositionPrefix, memberId, path);
            }
            return identity;
        }

        private static string AppendVirtualPath(
            string parent,
            string kind,
            string valueName,
            string value,
            bool numericValue = false)
        {
            string encodedValue = numericValue
                ? value
                : NeoJsonString.Quote(value);
            string prefix = (kind, valueName) switch
            {
                ("class", "schemaKey") => "/{\"kind\":\"class\",\"schemaKey\":",
                ("dictionary", "key") => "/{\"kind\":\"dictionary\",\"key\":",
                ("list", "index") => "/{\"kind\":\"list\",\"index\":",
                _ => "/{\"kind\":\"" + kind + "\"," + NeoJsonString.Quote(valueName) + ":",
            };
            return string.Concat(parent, prefix, encodedValue, "}");
        }

        /// <summary>
        /// The name half of the deterministic id: the row's authored-child
        /// provenance when it has one, and otherwise its position, spelled
        /// <c>path:{memberId}:{pathKey}</c> from the start of its
        /// <see cref="IdentityScope"/>.
        ///
        /// <para>Both runtimes must spell this identically or the same
        /// omitted value lands at two different ids. A member with no id is
        /// written as <see cref="InlineMemberSentinel"/> rather than as an
        /// empty segment, which is what the web emits for an inline
        /// declaration. A binding view's id is process-local, so a view is
        /// written as the type it stands for, after
        /// <see cref="StableViewPrefix"/>.</para>
        /// </summary>
        internal static string VirtualSourceIdentity(
            MemberValue row,
            Member member,
            string path)
        {
            if (!string.IsNullOrEmpty(row.sourceValueId))
                return row.sourceValueId!;
            return PositionalSourceIdentity(member.id, path);
        }

        internal static string PositionalSourceIdentity(string? memberId, string path) =>
            PositionName(PositionPrefix, StablePositionMemberId(memberId), path);

        private const string PositionPrefix = "path:";

        private static string PositionName(string prefix, string name, string path) =>
            string.Concat(prefix, name, ":", path);

        /// <summary><paramref name="path"/> spelled from where <paramref name="scope"/> starts.</summary>
        private static string PositionName(string prefix, string name, string path, IdentityScope scope)
        {
            if (scope.Outer is null)
                return PositionName(prefix, name, path);
            int length = prefix.Length + name.Length + 2 + path.Length - scope.PathLength;
            return string.Create(length, (prefix, name, path, start: scope.PathLength), static (text, parts) =>
            {
                parts.prefix.AsSpan().CopyTo(text);
                text = text.Slice(parts.prefix.Length);
                parts.name.AsSpan().CopyTo(text);
                text = text.Slice(parts.name.Length);
                text[0] = ':';
                text[1] = '$';
                parts.path.AsSpan(parts.start).CopyTo(text.Slice(2));
            });
        }

        /// <summary>The member id a position persists under. Byte-identical to the web's <c>stablePositionMemberId</c>.</summary>
        internal static string StablePositionMemberId(string? memberId)
        {
            if (string.IsNullOrEmpty(memberId))
                return InlineMemberSentinel;
            if (!NeoTypeBindingViews.IsViewId(memberId))
                return memberId;
            return NeoTypeBindingViews.StableId(memberId)
                ?? throw new InvalidOperationException($"Binding view {memberId} stands for no type argument.");
        }

        /// <summary>
        /// Stands in for the member id of an inline (id-less) declaration in
        /// a positional source identity. Byte-identical to the web's.
        /// </summary>
        internal const string InlineMemberSentinel = "<inline>";

        /// <summary>
        /// Starts the member id a listener descriptor stores for a binding
        /// view's position: the type the view stands for, spelled as the web
        /// spells it. Byte-identical to the web's.
        /// </summary>
        internal const string StableViewPrefix = "view:";

        /// <summary>
        /// uuidv5 (RFC 4122, SHA-1, big-endian) of
        /// <c>{bareRootId}:{sourceIdentity}</c> under the P75 namespace. A
        /// <c>system_</c> root keeps its prefix on the derived id and is
        /// hashed without it, so a platform record's virtual children stay in
        /// the platform namespace.
        /// </summary>
        internal static string VirtualValueId(string instanceRootId, string sourceIdentity)
        {
#if NET10_0_OR_GREATER
            return DerivedValueId(instanceRootId, VirtualNamespaceBytes, sourceIdentity, null);
#else
            using var sha1 = SHA1.Create();
            return VirtualValueId(instanceRootId, sourceIdentity, sha1);
#endif
        }

        private static string VirtualValueId(string instanceRootId, string sourceIdentity, SHA1 sha1) =>
            DerivedValueId(instanceRootId, VirtualNamespaceBytes, sourceIdentity, sha1);

        internal static string DerivedMemberValueId(string memberId)
        {
            using var sha1 = SHA1.Create();
            return DerivedValueId(memberId, MemberValueNamespaceBytes, null, sha1);
        }

        /// <summary>Whether an id has the UUIDv5 form of every derived id. Fresh rows have UUIDv4 ids.</summary>
        private static bool IsDerivedValueId(string valueId)
        {
            int start = valueId.StartsWith("system_", StringComparison.Ordinal) ? 7 : 0;
            return valueId.Length == start + 36
                && valueId[start + 14] == '5'
                && valueId[start + 19] is '8' or '9' or 'a' or 'b'
                && Guid.TryParseExact(valueId.AsSpan(start), "D", out _);
        }

        private static string DerivedValueId(string rootId, byte[] namespaceBytes, string? sourceIdentity, SHA1? sha1)
        {
            const string systemPrefix = "system_";
            bool isSystemRecord = rootId.StartsWith(systemPrefix, StringComparison.Ordinal);
            int rootStart = isSystemRecord ? systemPrefix.Length : 0;
            // A char encodes to at most three bytes. Sizing for that, not
            // for a count of each string, encodes every string once.
            int capacity = namespaceBytes.Length + 3 * (rootId.Length - rootStart)
                + (sourceIdentity is null ? 0 : 1 + 3 * sourceIdentity.Length);
            Span<byte> input = capacity <= 2048 ? stackalloc byte[capacity] : new byte[capacity];
            namespaceBytes.AsSpan().CopyTo(input);
            int length = namespaceBytes.Length;
            length += Encoding.UTF8.GetBytes(rootId.AsSpan(rootStart), input.Slice(length));
            if (sourceIdentity is not null)
            {
                input[length++] = (byte)':';
                length += Encoding.UTF8.GetBytes(sourceIdentity.AsSpan(), input.Slice(length));
            }
            Span<byte> hash = stackalloc byte[20];
#if NET10_0_OR_GREATER
            if (sha1 == null)
                SHA1.HashData(input.Slice(0, length), hash);
            else
#endif
            if (!sha1!.TryComputeHash(input.Slice(0, length), hash, out _))
                throw new InvalidOperationException("Could not derive a value identity.");
            hash[6] = (byte)((hash[6] & 0x0f) | 0x50);
            hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
            // The UUID's text is its first sixteen bytes in order.
            const string hex = "0123456789abcdef";
            Span<char> text = stackalloc char[36];
            int at = 0;
            for (int index = 0; index < 16; index++)
            {
                if (index is 4 or 6 or 8 or 10)
                    text[at++] = '-';
                text[at++] = hex[hash[index] >> 4];
                text[at++] = hex[hash[index] & 0x0f];
            }
            string valueId = new string(text);
            return isSystemRecord ? systemPrefix + valueId : valueId;
        }
    }
}
