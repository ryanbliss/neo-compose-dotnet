// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json.Linq;

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
        private NestedConstructorCapture? nestedConstructorCapture;
        private Dictionary<string, NestedConstructorCapture>? nestedConstructedRoots;
        private Dictionary<string, NestedConstructorCapture>? nestedConstructedRows;
        private readonly Dictionary<string, NestedReplayBoundary> nestedReplayBoundaries = new();
        private readonly Dictionary<string, HashSet<string>> nestedReplayRootsByOwner = new();

        private void InstallNestedReplayBoundary(NestedReplayBoundary boundary)
        {
            nestedReplayBoundaries[boundary.Root.id] = boundary;
            if (!nestedReplayRootsByOwner.TryGetValue(boundary.OwnerRootId, out var children))
                nestedReplayRootsByOwner[boundary.OwnerRootId] = children = new();
            children.Add(boundary.Root.id);
        }

        private void ClearNestedReplayBoundary(string rootId, bool planned)
        {
            if (nestedReplayRootsByOwner.Remove(rootId, out var children))
                foreach (string child in NeoCollections.Snapshot(children))
                    ClearVirtualInstanceRoot(child, planned: planned);
            if (nestedReplayBoundaries.Remove(rootId, out var boundary)
                && nestedReplayRootsByOwner.TryGetValue(boundary.OwnerRootId, out var siblings))
            {
                siblings.Remove(rootId);
                if (siblings.Count == 0)
                    nestedReplayRootsByOwner.Remove(boundary.OwnerRootId);
            }
        }

        internal bool TryGetReplayReference(string id, [NotNullWhen(true)] out MemberValue? row, NeoValueOwnership? ownership = null)
        {
            if (!isReplayingVirtualInstance || capturedValueReads is null)
                return Find(out row);
            var reads = ConsumedValueReads;
            using var capture = SuppressValueReads();
            bool found = Find(out row);
            reads?.Add(row is ObjectMemberValue { classId: not null } ? "identity:" + id : id);
            getterValueReadCapture?.Add(row is ObjectMemberValue { classId: not null } ? "identity:" + id : id);
            return found;

            bool Find([NotNullWhen(true)] out MemberValue? row)
            {
                if (ownership is not NeoValueOwnership store)
                    return TryGetValue(id, out row);
                // No store owns an argument that only its construction names,
                // but what the argument holds can also be a stored field's.
                return TryGetValue(store, id, out row)
                    || store == NeoValueOwnership.Asset && isReplayingVirtualInstance && TryGetValue(id, out row);
            }
        }

        /// <summary>
        /// <see cref="TryGetReplayReference(string, out MemberValue?, NeoValueOwnership?)"/>
        /// through a node the caller keeps, so repeated reads of one row
        /// look its id up once; null when no row is found. Overlays and
        /// replays take the id path. The row comes back as the return value:
        /// an out parameter would cost a GC write barrier on every read.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal MemberValue? ReadReplayReference(string id, ref NeoValueNode? node, NeoValueOwnership ownership)
        {
            if (isReplayingVirtualInstance)
            {
                TryGetReplayReference(id, out MemberValue? row, ownership);
                return row;
            }
            return ReadScriptRow(ownership, id, ref node);
        }

        // Every stored-member read calls this; only a replay records.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void ReadReplayField(string? id, string key)
        {
            if (isReplayingVirtualInstance && id is not null)
                NoteValueRead("field:" + id + "\n" + key);
        }

        private static string DependencyValueId(string dependency)
            => dependency.StartsWith("field:", StringComparison.Ordinal)
                ? dependency.Substring(6, dependency.IndexOf('\n') - 6)
                : dependency.StartsWith("identity:", StringComparison.Ordinal) ? dependency.Substring(9) : dependency;

        private MemberValue? PreviousReplayRow(string id) => sessionData.values.TryGetValue(id, out var session) ? session
            : saveData.values.TryGetValue(id, out var save) ? save
            : userSource.userData.values.TryGetValue(id, out var user) ? user
            : data.values.TryGetValue(id, out var asset) ? asset
            : VirtualRow(id, out var cached) ? cached : null;

        private static bool SameReplayIdentity(MemberValue? left, MemberValue? right)
            => ReferenceEquals(left, right) || left is not null && right is not null
                && left.GetType() == right.GetType() && left.classId == right.classId
                && left.IsRemoved == right.IsRemoved
                && NeoSemanticJson.MapsEqual(left.genericBindings, right.genericBindings)
                && (left is not ObjectMemberValue a || right is ObjectMemberValue b && a.HasPayload == b.HasPayload);

        private NestedReplayScope BeginNestedReplay()
        {
            var scope = new NestedReplayScope(this);
            declarativeReplayWrites = new();
            declarativeReplayReceiver = null;
            nestedConstructedRoots = null;
            nestedConstructedRows = null;
            nestedConstructorCapture = null;
            return scope;
        }

        private readonly struct NestedReplayScope : IDisposable
        {
            private readonly NeoClient client;
            private readonly List<DeclarativeReplayWrite>? answers;
            private readonly string? receiver;
            private readonly Dictionary<string, NestedConstructorCapture>? roots;
            private readonly Dictionary<string, NestedConstructorCapture>? rows;
            private readonly NestedConstructorCapture? capture;

            internal NestedReplayScope(NeoClient client)
            {
                this.client = client;
                answers = client.declarativeReplayWrites;
                receiver = client.declarativeReplayReceiver;
                roots = client.nestedConstructedRoots;
                rows = client.nestedConstructedRows;
                capture = client.nestedConstructorCapture;
            }

            public void Dispose()
            {
                client.declarativeReplayWrites = answers;
                client.declarativeReplayReceiver = receiver;
                client.nestedConstructedRoots = roots;
                client.nestedConstructedRows = rows;
                client.nestedConstructorCapture = capture;
            }
        }

        internal NestedConstructorCapture? BeginNestedConstructorCapture()
            => isReplayingVirtualInstance ? new NestedConstructorCapture(this) : null;

        // Passing a newly constructed class as an owned child does not consume
        // its contents. Reading one of its fields does: the enclosing replay
        // must then depend on the inputs that produced that field.
        internal void ReadNestedConstructorResult(string id)
        {
            if (nestedConstructedRows?.TryGetValue(id, out var producer) == true
                && producer.Root?.id != id)
            {
                producer.HasExternalReads = true;
                NoteValueReads(producer.Reads);
            }
        }

        internal sealed class NestedConstructorCapture : IDisposable
        {
            private readonly NeoClient client;
            private readonly HashSet<string>? previousReads;
            internal readonly NestedConstructorCapture? Parent;
            internal readonly HashSet<string> Reads;
            internal readonly HashSet<string> Allocations;
            internal HashSet<string>? Fields;
            internal ObjectMemberValue? Root;
            internal bool HasExternalWrites;
            internal bool HasExternalReads;
            private bool hasNestedConstructor;
            private bool complete;

            internal NestedConstructorCapture(NeoClient client)
            {
                this.client = client;
                Allocations = client.RentIdSet();
                Parent = client.nestedConstructorCapture;
                if (Parent is not null)
                    Parent.hasNestedConstructor = true;
                previousReads = client.capturedValueReads;
                // Only a capture with a parent can complete, and one that
                // does not hands its reads to the capture around it. With
                // no parent and nothing reading that capture, no one reads
                // these either.
                Reads = Parent is null && client.ConsumedValueReads is null
                    ? client.unreadValueReads
                    : client.RentIdSet();
                client.capturedValueReads = Reads;
                client.nestedConstructorCapture = this;
            }

            internal IDisposable ReadCallSite()
            {
                client.capturedValueReads = previousReads;
                return new NeoDisposableAction(() => client.capturedValueReads = Reads);
            }

            internal void Complete(ObjectMemberValue root,
                IReadOnlyList<NeoGeneratedTypesSupport.RuntimeConstructorField> fields)
            {
                Root = root;
                // Only a nested construction can keep its own reads. The outer
                // one filters its reads as it hands them back to the replay.
                if (Parent is null)
                {
                    if (previousReads is not null && Allocations.Count > 0
                        && !ReferenceEquals(Reads, client.unreadValueReads))
                    {
                        foreach (string read in Reads)
                        {
                            if (!Allocations.Contains(DependencyValueId(read)))
                                previousReads.Add(read);
                        }
                        // Dispose also forwards reads that arrive after Complete.
                        Reads.Clear();
                    }
                    return;
                }
                // Only independent leaf constructions can be replayed here.
                // Compound call-site fields need their original evaluator and
                // retain the enclosing replay instead.
                if (Allocations.Count > 0)
                    Reads.RemoveWhere(id => Allocations.Contains(DependencyValueId(id)));
                if (Reads.Count == 0 || hasNestedConstructor || HasExternalWrites || root.value is null)
                    return;
                foreach (var childId in root.value.Values)
                    if (client.ResolveValueRow(childId) is ObjectMemberValue { classId: not null })
                        return;
                foreach (var field in fields)
                    if (!root.value.TryGetValue(field.schemaKey, out var id) || client.ResolveValueRow(id) is ObjectMemberValue)
                        return;
                complete = true;
                foreach (var field in fields)
                    (Fields ??= new()).Add(field.schemaKey);
                // Most roots never complete an independent nested construction.
                (client.nestedConstructedRoots ??= new())[root.id] = this;
                foreach (string id in Allocations)
                    (client.nestedConstructedRows ??= new())[id] = this;
            }

            public void Dispose()
            {
                client.nestedConstructorCapture = Parent;
                client.capturedValueReads = previousReads;
                if (complete)
                    return;
                if (client.ConsumedValueReads is { } consumed)
                    consumed.UnionWith(Reads);
                // The stand-in set is the client's, not the pool's.
                if (!ReferenceEquals(Reads, client.unreadValueReads))
                    client.ReturnIdSet(Reads);
                client.ReturnIdSet(Allocations);
            }
        }

        private sealed class NestedReplayBoundary
        {
            internal ObjectMemberValue Root = null!;
            internal ObjectMemberValue NamespaceRoot = null!;
            internal string OwnerRootId = null!;
            internal IncomingDeclarativeAnswers? IncomingAnswers;
            internal NeoValueOwnership Ownership;
            internal string Path = null!;
            /// <summary>The scope of the root's children, or null for a root that names its own.</summary>
            internal IdentityScope? IdentityScope;
            internal readonly Dictionary<string, NestedCallSiteField> Fields = new();
            internal readonly Dictionary<string, string> Ids = new();
        }

        private readonly struct NestedCallSiteField
        {
            internal readonly MemberValue Row;
            internal readonly Member Member;
            internal readonly string Path;

            internal NestedCallSiteField(MemberValue row, Member member, string path)
            {
                Row = row;
                Member = member;
                Path = path;
            }
        }

        private void RestoreNestedCallSiteFields(VirtualExpansionNode graph, NestedReplayBoundary boundary)
        {
            graph.virtualId = boundary.Root.id;
            foreach (var child in graph.classChildren.Values)
                if (boundary.Ids.TryGetValue(child.path, out var id))
                    child.virtualId = id;
            foreach (var pair in boundary.Fields)
            {
                NestedCallSiteField field = pair.Value;
                if (graph.classChildren.TryGetValue(pair.Key, out var child))
                {
                    child.row = field.Row;
                    continue;
                }
                // The constructor alone leaves a constant to its shared
                // declaration value, so only the call site's write stores it.
                graph.EnsureClassChildren(boundary.Fields.Count);
                var added = new VirtualExpansionNode
                {
                    row = field.Row,
                    member = field.Member,
                    path = field.Path,
                    schemaKey = pair.Key,
                    virtualId = boundary.Ids[field.Path],
                    parent = graph,
                };
                added.partition = PartitionOf(added);
                graph.classChildren[pair.Key] = added;
            }
        }

        private void PartitionNestedReplay(VirtualExpansionNode graph, PreparedVirtualExpansion expansion,
            ObjectMemberValue instanceRoot, HashSet<string> temporaries)
        {
            // Only a captured nested construction can become a boundary. Most
            // roots have none.
            if (nestedConstructedRoots is null)
                return;
            Visit(graph);

            void Visit(VirtualExpansionNode node)
            {
                if (node != graph && nestedConstructedRoots!.TryGetValue(node.row.id, out var capture)
                    && node.effectiveId is string effectiveId
                    && !capture.HasExternalWrites && !capture.HasExternalReads
                    && expansion.Values.TryGetValue(effectiveId, out var row)
                    && row is ObjectMemberValue root && IsVirtualInstanceRoot(root)
                    && !NamesReplayTemporary(root.constructorArgs, temporaries)
                    && !HasNestedChildren(node))
                {
                    var boundary = new NestedReplayBoundary
                    {
                        Root = root,
                        NamespaceRoot = instanceRoot,
                        OwnerRootId = instanceRoot.id,
                        Path = node.path,
                        IdentityScope = node.childScope,
                        Ownership = expansion.Ownership[effectiveId]
                    };
                    foreach (var child in node.classChildren.Values)
                        boundary.Ids[child.path] = child.virtualId;
                    if (capture.Fields is not null)
                    {
                        foreach (string field in capture.Fields)
                            if (node.classChildren.TryGetValue(field, out var child)
                                && child.effectiveId is string fieldId && expansion.Values.TryGetValue(fieldId, out var fieldRow))
                                boundary.Fields[field] = new NestedCallSiteField(fieldRow, child.member, child.path);
                    }
                    var nested = new PreparedVirtualExpansion(root) { Boundary = boundary };
                    Move(node, nested, isRoot: true);
                    expansion.Nested.Add(nested);
                    return;
                }
                if (!node.HasChildren)
                    return;
                foreach (var child in node.classChildren.Values)
                    Visit(child);
                foreach (var child in node.listChildren)
                    Visit(child);
                foreach (var child in node.dictionaryChildren.Values)
                    Visit(child);
                if (node.comparerChild is not null)
                    Visit(node.comparerChild);
            }

            // A boundary replays its root alone from the recipe, after this
            // replay reclaims its temporary rows. An argument the nested
            // construction does not keep as its own field still names one of
            // them, so only the enclosing recipe can rebuild it.
            static bool NamesReplayTemporary(Dictionary<string, JToken?>? args, HashSet<string> temporaries)
            {
                if (args is not null)
                    foreach (var arg in args.Values)
                        if (arg is not null && NamesTemporary(arg, temporaries))
                            return true;
                return false;
            }

            static bool NamesTemporary(JToken token, HashSet<string> temporaries)
            {
                if (token.Type == JTokenType.String)
                    return temporaries.Contains(token.Value<string>()!);
                foreach (var child in token.Children())
                    if (NamesTemporary(child, temporaries))
                        return true;
                return false;
            }

            static bool HasNestedChildren(VirtualExpansionNode node)
            {
                foreach (var child in node.classChildren.Values)
                    if (child.classChildren.Count != 0 || child.listChildren.Count != 0
                        || child.dictionaryChildren.Count != 0 || child.comparerChild is not null)
                        return true;
                return false;
            }

            void Move(VirtualExpansionNode node, PreparedVirtualExpansion nested, bool isRoot = false)
            {
                string id = node.effectiveId!;
                if (expansion.Values.Remove(id, out var value))
                {
                    nested.Values[id] = value;
                    nested.Ownership[id] = expansion.Ownership[id];
                    expansion.Ownership.Remove(id);
                }
                if (expansion.Footprint.Remove(id))
                    nested.Footprint.Add(id);
                if (expansion.ClassChildren.Remove(id, out var children))
                {
                    nested.ClassChildren[id] = children;
                    nested.ClassParentOwnership[id] = expansion.ClassParentOwnership[id];
                    expansion.ClassParentOwnership.Remove(id);
                }
                var listenerKey = (node.effectiveOwnership, id);
                if (expansion.ListenerDefaults.Remove(listenerKey, out var listeners))
                    nested.ListenerDefaults[listenerKey] = listeners;
                // The root's placement belongs to its enclosing collection.
                if (!isRoot && expansion.Placements.Remove(id, out var placement))
                {
                    placement.address.rootId = nested.Root.id;
                    nested.Placements[id] = placement;
                }
                foreach (var child in node.classChildren.Values)
                    Move(child, nested);
                foreach (var child in node.listChildren)
                    Move(child, nested);
                foreach (var child in node.dictionaryChildren.Values)
                    Move(child, nested);
                if (node.comparerChild is not null)
                    Move(node.comparerChild, nested);
            }
        }
    }
}
