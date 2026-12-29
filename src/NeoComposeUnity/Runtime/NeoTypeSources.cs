// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NeoCompose.Runtime
{
    /// <summary>The row a <see cref="NeoTypeSource"/> points at: a binding node of a class, or a box row.</summary>
    internal sealed class NeoTypeSourceOrigin
    {
        internal NeoTypeSourceOrigin(string valueId, string? classId)
        {
            ValueId = valueId;
            ClassId = classId;
        }

        internal string ValueId
        {
            get;
        }

        /// <summary>The binding node's class; null for a box row.</summary>
        internal string? ClassId
        {
            get;
        }
    }

    /// <summary>
    /// One placed position: the row, the member it sits under (a schema
    /// member or a binding view; null for an ownerless row), and its type
    /// twice, read against its source and closed. <see cref="Declared"/>'s
    /// open arms mark the params of its declaring scope.
    /// </summary>
    internal sealed class NeoTypeSourcePosition
    {
        internal NeoTypeSourcePosition(
            string valueId,
            Member? placement,
            TypeBinding sourced,
            TypeBinding concrete,
            NeoTypeSourceOrigin? origin,
            TypeBinding declared,
            string? templateClassId)
        {
            ValueId = valueId;
            Placement = placement;
            Sourced = sourced;
            Concrete = concrete;
            Origin = origin;
            Declared = declared;
            TemplateClassId = templateClassId;
        }

        internal string ValueId
        {
            get;
        }

        /// <summary>This position for another row, such as a sibling entry.</summary>
        internal NeoTypeSourcePosition At(string valueId) =>
            ReferenceEquals(valueId, ValueId)
                ? this
                : new NeoTypeSourcePosition(valueId, Placement, Sourced, Concrete, Origin, Declared, TemplateClassId);

        internal Member? Placement
        {
            get;
        }

        internal TypeBinding Sourced
        {
            get;
        }

        internal TypeBinding Concrete
        {
            get;
        }

        /// <summary>The nearest owning binding node or box row, or null.</summary>
        internal NeoTypeSourceOrigin? Origin
        {
            get;
        }

        internal TypeBinding Declared
        {
            get;
        }

        /// <summary>
        /// Under a member default that uses its owning class's params (§12.1),
        /// that class: its params stay open in each type, with no row to name.
        /// </summary>
        internal string? TemplateClassId
        {
            get;
        }
    }

    /// <summary>What P127 §12.1 requires of one placed row.</summary>
    internal readonly struct NeoTypeSourceRequirement
    {
        internal NeoTypeSourceRequirement(
            MemberValueBase row,
            NeoTypeSourcePosition position,
            string[]? stampParams,
            Dictionary<string, TypeBinding>? spelledStamp,
            NeoTypeSource? typeSource,
            string? bindingClassId)
        {
            Row = row;
            RowId = position.ValueId;
            Position = position;
            StampParams = stampParams;
            SpelledStamp = spelledStamp;
            TypeSource = typeSource;
            BindingClassId = bindingClassId;
        }

        /// <summary>A row whose kind takes no type from its position: it stores no stamp and no typeSource.</summary>
        internal NeoTypeSourceRequirement(MemberValueBase row, string rowId)
        {
            Row = row;
            RowId = rowId;
            Position = null;
            StampParams = null;
            SpelledStamp = null;
            TypeSource = null;
            BindingClassId = null;
        }

        private NeoTypeSourceRequirement(MemberValueBase row, NeoTypeSourceRequirement placed)
        {
            Row = row;
            RowId = placed.RowId;
            Position = placed.Position;
            StampParams = placed.StampParams;
            SpelledStamp = placed.SpelledStamp;
            TypeSource = placed.TypeSource;
            BindingClassId = placed.BindingClassId;
        }

        /// <summary>This requirement of <paramref name="row"/>, such as a copy staged for the write.</summary>
        internal NeoTypeSourceRequirement Of(MemberValueBase row) => new(row, this);

        internal MemberValueBase Row
        {
            get;
        }

        internal string RowId
        {
            get;
        }

        /// <summary>Where the row sits; null for a row whose kind takes no type from it.</summary>
        internal NeoTypeSourcePosition? Position
        {
            get;
        }

        /// <summary>A binding node's stamped params; null where the row may store no stamp, empty for a class that closes nothing.</summary>
        internal string[]? StampParams
        {
            get;
        }

        /// <summary>The stamp the position spells, for a binding node whose type does.</summary>
        internal Dictionary<string, TypeBinding>? SpelledStamp
        {
            get;
        }

        /// <summary>The typeSource the row must store; null where it stores none.</summary>
        internal NeoTypeSource? TypeSource
        {
            get;
        }

        /// <summary>The class a binding node stores; null elsewhere.</summary>
        internal string? BindingClassId
        {
            get;
        }
    }

    /// <summary>The rows one walk reads. A row it doesn't hold is skipped with its subtree.</summary>
    internal interface INeoTypeSourceGraph
    {
        MemberValueBase? Row(string valueId);

        /// <summary>An unordered list's entry ids, by <c>containerId</c>.</summary>
        IEnumerable<string> UnorderedEntryIds(string containerId);
    }

    /// <summary>
    /// P127 §12.1, the compose <c>type-source-walk.ts</c> and
    /// <c>type-sources.ts</c>. One walk places each row: a
    /// <c>genericBindings</c> stamp only on a binding node, which always
    /// stores its class; a <see cref="NeoTypeSource"/> on each open container
    /// and each class row in a declared generic slot; nothing on a scalar.
    /// Writers apply it where they create rows (<see cref="PlaceCreatedUnder"/>, <see cref="PlaceConstructed"/>) and
    /// validators compare against it (<see cref="Violation"/>). Readers
    /// resolve a placed row in at most one hop and never climb its owners
    /// (<see cref="PlacedRowType"/>, <see cref="PlacedRowStamp"/>).
    /// </summary>
    internal static class NeoTypeSources
    {
        private static string[] ExtendPath(string[] path, string key)
        {
            var result = new string[path.Length + 1];
            path.CopyTo(result, 0);
            result[path.Length] = key;
            return result;
        }

        private const string SourceOwnerClassId = "$type-source";
        private const string DeclaredOwnerClassId = "$declared";
        private const string DependentParam = "*";

        private static readonly TypeDefinition SourceOwner = new(MemberKind.Class, classId: SourceOwnerClassId);
        private static readonly TypeDefinition DeclaredOwner = new(MemberKind.Class, classId: DeclaredOwnerClassId);
        private static readonly TypeBinding SourceDependent = TypeBinding.Open(SourceOwner, DependentParam);
        private static readonly TypeBinding ClosedUnknown = TypeBinding.Closed(new TypeHead(MemberKind.Object, true));
        private static readonly Dictionary<string, TypeBinding> NoEnv = new(StringComparer.Ordinal);

        // ------------------------------------------------------------------
        // Positions.
        // ------------------------------------------------------------------

        /// <summary>
        /// The position of a root placed under <paramref name="placement"/>.
        /// A static root reads the params its declaring class closes through
        /// its chain's <c>extends</c> bindings. Null where no type spells the
        /// member, so nothing under it is typed by a param.
        /// </summary>
        internal static NeoTypeSourcePosition? RootPosition(
            NeoClient client,
            string valueId,
            Member placement,
            string? declaringClassId = null,
            Func<string, TypeBinding?>? ownArgument = null)
        {
            if (!HasTypeBinding(client, placement))
                return null;
            Dictionary<string, TypeBinding> env = declaringClassId is null
                ? NoEnv
                : ClassSourcedEnv(client, declaringClassId, ownArgument ?? (_ => null));
            TypeBinding type = SourcedMemberType(client, placement, env);
            return new NeoTypeSourcePosition(valueId, placement, type, type, null, DeclaredMemberType(client, placement), null);
        }

        /// <summary>The position of an ownerless row: always a binding node.</summary>
        internal static NeoTypeSourcePosition OwnerlessPosition(string valueId) =>
            new(valueId, null, ClosedUnknown, ClosedUnknown, null, ClosedUnknown, null);

        /// <summary>The position of a root whose record spells its closed class type, such as a variant root: never a binding node.</summary>
        internal static NeoTypeSourcePosition TypedRootPosition(string valueId, TypeBinding type) =>
            new(valueId, NeoTypeBindingViews.View(type), type, type, null, type, null);

        /// <summary>
        /// The position of a member default's inline root (§12.1), which has
        /// no row id: <paramref name="valueId"/> is the id its graph holds it
        /// under. A default that uses <paramref name="owningClassId"/>'s
        /// params is a template: its descendants store their type open, with
        /// no row to name. Null where no type spells the member.
        /// </summary>
        internal static NeoTypeSourcePosition? DefaultRootPosition(
            NeoClient client,
            string valueId,
            Member placement,
            string? owningClassId)
        {
            if (!HasTypeBinding(client, placement))
                return null;
            Dictionary<string, TypeBinding> env = owningClassId is null
                ? NoEnv
                : ClassSourcedEnv(
                    client,
                    owningClassId,
                    paramId => TypeBinding.Open(new TypeDefinition(MemberKind.Class, classId: owningClassId), paramId));
            TypeBinding type = SourcedMemberType(client, placement, env);
            return new NeoTypeSourcePosition(
                valueId,
                placement,
                type,
                type,
                null,
                DeclaredMemberType(client, placement),
                owningClassId);
        }

        /// <summary>
        /// The typeSource <paramref name="member"/>'s inline default root
        /// stores once read as row <paramref name="root"/> (§12.1): open over
        /// its owning class's params, with no valueId, for a template default;
        /// closed for a closed one. Its stored descendants carry their own
        /// from the export. Depends only on the schema, so it's memoized per
        /// member until the client's schema resolutions reset.
        /// </summary>
        internal static NeoTypeSource? DefaultRootTypeSource(NeoClient client, Member member, MemberValue root)
        {
            object resolution = client.SchemaResolution;
            if (ReferenceEquals(Volatile.Read(ref member.defaultRootTypeSourceResolution), resolution))
                return member.defaultRootTypeSource;
            NeoTypeSource? typeSource = null;
            if (root is ObjectMemberValue or ArrayMemberValue)
            {
                Member placement = SchemaMember(client, member);
                var graph = new RowsGraph(id => id == root.id ? root : null, _ => Array.Empty<string>());
                Walk(
                    client,
                    graph,
                    DefaultRootPosition(client, root.id, placement, client.SchemaOwnerClassId(placement.id)),
                    placed =>
                    {
                        if (placed.RowId == root.id)
                            typeSource = placed.TypeSource;
                    });
            }
            member.defaultRootTypeSource = typeSource;
            Volatile.Write(ref member.defaultRootTypeSourceResolution, resolution);
            return typeSource;
        }

        // ------------------------------------------------------------------
        // The walk.
        // ------------------------------------------------------------------

        /// <summary>
        /// Walks the rows under <paramref name="position"/>, parent first,
        /// and hands each placed row what the placement rule requires of it.
        /// </summary>
        /// <param name="within">
        /// When given, the walk skips a row this rejects, and with it the rows
        /// only that row reaches.
        /// </param>
        internal static void Walk(
            NeoClient client,
            INeoTypeSourceGraph graph,
            NeoTypeSourcePosition? position,
            Action<NeoTypeSourceRequirement> visit,
            Func<string, bool>? within = null)
        {
            if (position is null)
                return;
            Walk(client, graph, new[] { position }, visit, within);
        }

        private static void Walk(
            NeoClient client, INeoTypeSourceGraph graph, IEnumerable<NeoTypeSourcePosition> positions,
            Action<NeoTypeSourceRequirement> visit, Func<string, bool>? within = null)
        {
            WalkScratch scratch = WalkScratch.Rent();
            try
            {
                HashSet<string> seen = scratch.Seen;
                // Each child waits with the row its parent read at it.
                Stack<(NeoTypeSourcePosition? Position, string ValueId, MemberValueBase? Row)> pending = scratch.Pending;
                foreach (NeoTypeSourcePosition position in positions)
                    pending.Push((position, position.ValueId, null));
                Func<string, IEnumerable<string>> unorderedEntryIds = graph.UnorderedEntryIds;
                Func<string, MemberValueBase?> rows = graph.Row;
                while (pending.Count > 0)
                {
                    (NeoTypeSourcePosition? next, string valueId, MemberValueBase? read) = pending.Pop();
                    if (!seen.Add(valueId))
                        continue;
                    if (within is not null && !within(valueId))
                        continue;
                    // A moving graph may reference shared assets. Their authored
                    // placement stays fixed, but remains available for type lookups.
                    if (graph is PlanGraph && read is MemberValue stored && client.IsImmutableAsset(stored))
                        continue;
                    // Nothing is required of a row its parent pushed without a position.
                    if (next is null)
                    {
                        visit(new NeoTypeSourceRequirement(read!, valueId));
                        continue;
                    }
                    if ((read ?? rows(valueId)) is not MemberValueBase row)
                        continue;
                    Place(client, row, next, visit, scratch.Push, unorderedEntryIds, rows, true, scratch.PushUntyped);
                }
            }
            finally
            {
                WalkScratch.Return(scratch);
            }
        }

        /// <summary>
        /// One walk's visited ids and waiting positions. Most walks place a
        /// handful of rows, so a finished walk leaves its scratch for the next;
        /// a walk that starts inside another takes its own.
        /// </summary>
        private sealed class WalkScratch
        {
            private const int RetainedRows = 1024;

            [ThreadStatic]
            private static WalkScratch? idle;

            internal readonly HashSet<string> Seen = new(StringComparer.Ordinal);
            internal readonly Stack<(NeoTypeSourcePosition? Position, string ValueId, MemberValueBase? Row)> Pending = new();
            internal readonly Action<NeoTypeSourcePosition, MemberValueBase> Push;
            internal readonly Action<string, MemberValueBase> PushUntyped;

            private WalkScratch()
            {
                Push = (position, row) => Pending.Push((position, position.ValueId, row));
                PushUntyped = (valueId, row) => Pending.Push((null, valueId, row));
            }

            internal static WalkScratch Rent()
            {
                WalkScratch scratch = idle ?? new WalkScratch();
                idle = null;
                return scratch;
            }

            internal static void Return(WalkScratch scratch)
            {
                // A large walk's tables would cost every later walk their clear.
                if (scratch.Seen.Count > RetainedRows)
                    return;
                scratch.Seen.Clear();
                scratch.Pending.Clear();
                idle = scratch;
            }
        }

        /// <summary>Writes the placement rule onto the rows under <paramref name="position"/>.</summary>
        internal static void Place(NeoClient client, INeoTypeSourceGraph graph, NeoTypeSourcePosition? position) =>
            Walk(client, graph, position, Apply);

        /// <summary>The placement rule's refusals for the rows under <paramref name="position"/> (§12.2), one message each.</summary>
        internal static List<string> Violations(NeoClient client, INeoTypeSourceGraph graph, NeoTypeSourcePosition? position)
        {
            var violations = new List<string>();
            Walk(client, graph, position, placed =>
            {
                if (Violation(placed) is string violation)
                    violations.Add(violation);
            });
            return violations;
        }

        /// <summary>
        /// Places one row and hands each child it reaches to
        /// <paramref name="push"/>. <paramref name="wants"/> filters children
        /// before their position is built, so a caller following one path
        /// allocates only that child's, and <paramref name="push"/> takes the
        /// row it answered. A class row's constructor arguments are children
        /// only when <paramref name="constructorArguments"/> is set. A walk
        /// that only visits takes a child whose kind takes no type from its
        /// position through <paramref name="untyped"/>, with no position.
        /// </summary>
        private static void Place(
            NeoClient client,
            MemberValueBase row,
            NeoTypeSourcePosition position,
            Action<NeoTypeSourceRequirement>? visit,
            Action<NeoTypeSourcePosition, MemberValueBase> push,
            Func<string, IEnumerable<string>> unorderedEntryIds,
            Func<string, MemberValueBase?> wants,
            bool constructorArguments,
            Action<string, MemberValueBase>? untyped = null)
        {
            Member? declared = position.Placement;
            bool structured = row is ObjectMemberValue or ArrayMemberValue or ObjectMemberValueBase or ArrayMemberValueBase;
            if (structured && ContainerValue(row) is null)
            {
                visit?.Invoke(new NeoTypeSourceRequirement(row, position, null, null, null, null));
                return;
            }
            if (row.valueType is not null)
            {
                PlaceBoxRow(client, row, position, visit, push, unorderedEntryIds, wants, untyped);
                return;
            }
            if (!structured)
            {
                visit?.Invoke(new NeoTypeSourceRequirement(row, position, null, null, null, null));
                return;
            }
            // A class row names its class, even in a template's open slot.
            if (row.classId is string rowClassId)
            {
                PlaceClassRow(client, row, rowClassId, position, IsBindingNodePlacement(client, declared), visit, push, wants, constructorArguments, untyped: untyped);
                return;
            }
            // A type-parameter slot reads through its bound type's view, whose
            // class a row of that class omits.
            Member member = TypedMember(declared, position.Concrete);
            if (IsClassSlot(member))
            {
                PlaceClassRow(client, row, SlotClassId(member), position, IsBindingNodePlacement(client, declared), visit, push, wants, constructorArguments, untyped: untyped);
                return;
            }
            bool container = member is ListMember or DictionaryMember or TupleMember;
            visit?.Invoke(new NeoTypeSourceRequirement(
                row,
                position,
                null,
                null,
                container && (HasOpenArm(position.Declared) || NamesSourceBinding(position.Sourced, position.TemplateClassId))
                    ? TypeSourceOf(position.Origin, position.Sourced, position.Concrete, position.TemplateClassId)
                    : null,
                null));
            if (container)
                PushEntries(client, row, member, position, push, unorderedEntryIds, wants, untyped);
        }

        /// <summary>A kind whose value is a row of its own (§12.1).</summary>
        internal static bool ConstructorArgumentStoresRow(MemberKind kind) =>
            kind is MemberKind.Class or MemberKind.Interface or MemberKind.Object or MemberKind.List
                or MemberKind.Set or MemberKind.Dictionary or MemberKind.Tuple;

        internal static bool ConstructorArgumentStoresRow(TypeInfo type) =>
            ConstructorArgumentStoresRow(type.type)
            || NeoTypeRules.Plain(type) is LookupTypeInfo { collectionMemberId: null };

        private static object? ContainerValue(MemberValueBase row) => row switch
        {
            ObjectMemberValue objectRow => objectRow.value,
            ArrayMemberValue arrayRow => arrayRow.value,
            ObjectMemberValueBase objectBase => objectBase.value,
            ArrayMemberValueBase arrayBase => arrayBase.value,
            _ => null,
        };

        private static bool IsClassSlot(Member member) =>
            member is ClassMember classMember && classMember.DeclaredClassId is not null;

        private static string SlotClassId(Member member) =>
            (member as ClassMember)?.DeclaredClassId
                ?? throw new InvalidOperationException("A class row needs a class slot or its own classId.");

        /// <summary>
        /// The member a row is read through: its schema member, or the
        /// binding view of its closed type where the schema member is a type
        /// parameter.
        /// </summary>
        private static Member TypedMember(Member? declared, TypeBinding concrete)
        {
            if (declared is not null and not GenericMember)
                return declared;
            if (!IsFullyClosed(concrete))
                throw new InvalidOperationException($"A placed row's type is open where its placement closes it ({concrete.Kind}).");
            return NeoTypeBindingViews.View(concrete);
        }

        private static void PlaceBoxRow(
            NeoClient client,
            MemberValueBase row,
            NeoTypeSourcePosition position,
            Action<NeoTypeSourceRequirement>? visit,
            Action<NeoTypeSourcePosition, MemberValueBase> push,
            Func<string, IEnumerable<string>> unorderedEntryIds,
            Func<string, MemberValueBase?> wants,
            Action<string, MemberValueBase>? untyped)
        {
            TypeBinding valueType = row.valueType!;
            visit?.Invoke(new NeoTypeSourceRequirement(row, position, null, null, null, null));
            Member? payload = NeoTypeBindingViews.PayloadView(valueType, out _);
            if (payload is not (ListMember or DictionaryMember or TupleMember))
                return;
            PushEntries(
                client,
                row,
                payload,
                new NeoTypeSourcePosition(
                    position.ValueId,
                    payload,
                    SourcePathType(Array.Empty<string>()),
                    valueType,
                    new NeoTypeSourceOrigin(position.ValueId, null),
                    valueType,
                    null),
                push,
                unorderedEntryIds,
                wants,
                untyped);
        }

        private static void PlaceClassRow(
            NeoClient client,
            MemberValueBase row,
            string classId,
            NeoTypeSourcePosition position,
            bool bindingPlacement,
            Action<NeoTypeSourceRequirement>? visit,
            Action<NeoTypeSourcePosition, MemberValueBase> push,
            Func<string, MemberValueBase?> wants,
            bool constructorArguments,
            bool fields = true,
            Func<string, MemberValueBase?>? argumentRows = null,
            Action<string, MemberValueBase>? untyped = null)
        {
            NeoClassNode node = client.ResolveClassNode(classId);
            string[] ownParams = node.OwnParamIds;
            Dictionary<string, TypeBinding>? stored = (row as MemberValue)?.genericBindings;
            ClassRowEnv env = ReadsNoParam(node, row, stored, position, bindingPlacement)
                ? new ClassRowEnv(
                    NoEnv,
                    NoEnv,
                    null,
                    null,
                    bindingPlacement,
                    bindingPlacement ? new NeoTypeSourceOrigin(position.ValueId, classId) : position.Origin,
                    null,
                    null)
                : ReadClassRowEnv(client, node, row, stored, position, bindingPlacement, wants, visit is not null);
            // A class row in a declared generic slot stores its own type (§12.1).
            visit?.Invoke(new NeoTypeSourceRequirement(
                row,
                position,
                env.BindingNode ? ownParams : null,
                env.Spelled,
                env.TypeSource,
                env.BindingNode ? classId : null));
            // A binding node with no stamp leaves its fields' types unknown.
            if (env.BindingNode && ownParams.Length > 0 && stored is null && env.Spelled is null)
                return;
            // Pushed first, so a field holding the same row places it.
            if (constructorArguments)
                PushConstructorArguments(client, node, row, classId, env.Sourced, env.Concrete, env.Origin, position.TemplateClassId, push, argumentRows ?? wants);
            if (!fields || ContainerValue(row) is not Dictionary<string, string> fieldValues)
                return;
            IList<MergedSchemaEntry> surface = node.Surface;
            ClassPlacements placements = node.typeSourcePlacements ??= new ClassPlacements(surface.Count);
            // A sparse row stores few of its class's members: visit those.
            bool sparse = node.StoresFew(fieldValues);
            Span<int> held = stackalloc int[sparse ? fieldValues.Count : 0];
            int count = sparse ? node.SurfaceIndexes(fieldValues, held) : surface.Count;
            for (int at = 0; at < count; at++)
            {
                int index = sparse ? held[at] : at;
                MergedSchemaEntry entry = surface[index];
                if (!fieldValues.TryGetValue(entry.schemaKey, out string? childId) || childId is null)
                    continue;
                if (wants(childId) is not MemberValueBase childRow)
                    continue;
                PlacedMember? placed = placements.Members[index];
                if (placed is null)
                {
                    if (!client.TryGetMember(entry.memberId, out Member? found))
                        throw new InvalidOperationException($"Class \"{classId}\" names missing member \"{entry.memberId}\" at \"{entry.schemaKey}\".");
                    placements.Members[index] = placed = new PlacedMember(found, HasTypeBinding(client, found));
                }
                // No type spells it, so no row under it is typed by a param.
                if (!placed.Typed)
                    continue;
                Member child = placed.Member;
                DeclaredType declared = placed.Declared ??= Declared(client, child);
                if (!declared.namesParam)
                {
                    // Nothing is required of such a row, wherever it sits.
                    if (untyped is not null && IsUntyped(childRow))
                    {
                        untyped(childId, childRow);
                        continue;
                    }
                    push(new NeoTypeSourcePosition(childId, child, declared.type, declared.type, env.Origin, declared.type, position.TemplateClassId), childRow);
                    continue;
                }
                TypeBinding sourced = env.SharedSourced is { } sharedSourced
                    ? sharedSourced.MemberType(index, surface.Count, child, declared)
                    : InEnv(child, declared, env.Sourced);
                TypeBinding concrete = env.SharedConcrete is { } sharedConcrete
                    ? sharedConcrete.MemberType(index, surface.Count, child, declared)
                    : InEnv(child, declared, env.Concrete);
                push(new NeoTypeSourcePosition(childId, child, sourced, concrete, env.Origin, declared.type, position.TemplateClassId), childRow);
            }
        }

        /// <summary>
        /// Whether a row's kind takes no type from its position: a scalar
        /// with no box, or a container row that holds no value.
        /// </summary>
        private static bool IsUntyped(MemberValueBase row) =>
            row is ObjectMemberValue or ArrayMemberValue or ObjectMemberValueBase or ArrayMemberValueBase
                ? ContainerValue(row) is null
                : row.valueType is null;

        /// <summary>The environments one class row reads its members in, and what its placement requires of it.</summary>
        private readonly struct ClassRowEnv
        {
            internal ClassRowEnv(
                Dictionary<string, TypeBinding> concrete,
                Dictionary<string, TypeBinding> sourced,
                SharedEnv? sharedConcrete,
                SharedEnv? sharedSourced,
                bool bindingNode,
                NeoTypeSourceOrigin? origin,
                Dictionary<string, TypeBinding>? spelled,
                NeoTypeSource? typeSource)
            {
                Concrete = concrete;
                Sourced = sourced;
                SharedConcrete = sharedConcrete;
                SharedSourced = sharedSourced;
                BindingNode = bindingNode;
                Origin = origin;
                Spelled = spelled;
                TypeSource = typeSource;
            }

            internal readonly Dictionary<string, TypeBinding> Concrete;
            internal readonly Dictionary<string, TypeBinding> Sourced;

            // Set where every row at this placement reads the same environment.
            internal readonly SharedEnv? SharedConcrete;
            internal readonly SharedEnv? SharedSourced;
            internal readonly bool BindingNode;
            internal readonly NeoTypeSourceOrigin? Origin;
            internal readonly Dictionary<string, TypeBinding>? Spelled;
            internal readonly NeoTypeSource? TypeSource;
        }

        /// <summary>
        /// The environments of a class row whose chain declares a param, or
        /// whose position spells or sources one. A declared slot's depend
        /// only on the slot's types, so every row in that slot shares them.
        /// </summary>
        private static ClassRowEnv ReadClassRowEnv(
            NeoClient client,
            NeoClassNode node,
            MemberValueBase row,
            Dictionary<string, TypeBinding>? stored,
            NeoTypeSourcePosition position,
            bool bindingPlacement,
            Func<string, MemberValueBase?> wants,
            bool typeSource)
        {
            string classId = node.Id;
            string[] ownParams = node.OwnParamIds;
            ClassPlacements placements = node.typeSourcePlacements ??= new ClassPlacements(node.Surface.Count);
            if (!bindingPlacement)
            {
                SlotEnv slot = placements.Slot(client, classId, ownParams, position);
                // A slot that can't spell the row's own arguments, such as a
                // generic subclass in a base-class slot, makes the row a binding
                // node too.
                if (slot.Sourced is { } slotSourced)
                {
                    return new ClassRowEnv(
                        slot.Concrete.Bindings,
                        slotSourced.Bindings,
                        slot.Concrete,
                        slotSourced,
                        false,
                        position.Origin,
                        null,
                        typeSource && ownParams.Length > 0 ? slot.TypeSource(position, classId, ownParams) : null);
                }
            }
            Dictionary<string, TypeBinding>? spelled = SpelledStamp(position.Concrete, classId, ownParams)
                ?? (stored is null
                    ? DeterminedStamp(client, classId, ownParams, position.Concrete)
                        ?? PreviousPlacementStamp(position.ValueId, row, classId, ownParams, wants)
                    : null);
            // Rows with no stamp all read the chain's own bindings.
            SharedEnv? unstamped = stored is null && spelled is null
                ? placements.Unstamped ??= new SharedEnv(ClassSourcedEnv(client, classId, NoArgument))
                : null;
            Dictionary<string, TypeBinding> concrete = unstamped?.Bindings ?? StampedEnv(client, classId, (stored ?? spelled)!);
            SharedEnv sourced = placements.BindingSourced ??= new SharedEnv(ClassSourcedEnv(client, classId, OwnSourcePath));
            return new ClassRowEnv(
                concrete,
                sourced.Bindings,
                unstamped,
                sourced,
                true,
                new NeoTypeSourceOrigin(position.ValueId, classId),
                spelled,
                null);
        }

        private static readonly Func<string, TypeBinding?> NoArgument = _ => null;
        private static readonly Func<string, TypeBinding?> OwnSourcePath = paramId => SourcePathType(new[] { paramId });

        private static Dictionary<string, TypeBinding> StampedEnv(NeoClient client, string classId, Dictionary<string, TypeBinding> stamp) =>
            ClassSourcedEnv(client, classId, id => stamp.TryGetValue(id, out TypeBinding? bound) ? bound : null);

        /// <summary>
        /// What the walk reads of one class, kept on its node for the schema
        /// resolution the node lasts: each surface member with whether a type
        /// spells it, and the environments its rows read their members in.
        /// </summary>
        internal sealed class ClassPlacements
        {
            // A class whose rows each sit under their own type would keep a slot per row.
            private const int RetainedSlots = 64;

            internal readonly PlacedMember?[] Members;
            internal SharedEnv? Unstamped;
            internal SharedEnv? BindingSourced;
            private Dictionary<SlotKey, SlotEnv>? slots;
            private Dictionary<ConstructorRecord, PlacedParameter?[]>? parameters;

            /// <summary>The parameters of one of this class's constructors, each filled in once a row is read under it.</summary>
            internal PlacedParameter?[] Parameters(ConstructorRecord constructor)
            {
                parameters ??= new Dictionary<ConstructorRecord, PlacedParameter?[]>();
                if (!parameters.TryGetValue(constructor, out PlacedParameter?[]? placed) || placed.Length != constructor.argumentTypes.Length)
                    parameters[constructor] = placed = new PlacedParameter?[constructor.argumentTypes.Length];
                return placed;
            }

            internal ClassPlacements(int surfaceCount)
            {
                Members = new PlacedMember?[surfaceCount];
            }

            /// <summary>The environments of a row of this class in the declared slot at <paramref name="position"/>.</summary>
            internal SlotEnv Slot(NeoClient client, string classId, string[] ownParams, NeoTypeSourcePosition position)
            {
                var key = new SlotKey(position.Concrete, position.Sourced, position.TemplateClassId);
                if (slots is not null && slots.TryGetValue(key, out SlotEnv? slot))
                {
                    return slot;
                }
                slot = SlotEnv.Read(client, classId, ownParams, position);
                slots ??= new Dictionary<SlotKey, SlotEnv>();
                if (slots.Count < RetainedSlots)
                    slots.Add(key, slot);
                return slot;
            }
        }

        /// <summary>One surface member as the walk reads it.</summary>
        internal sealed class PlacedMember
        {
            internal readonly Member Member;
            internal readonly bool Typed;
            internal DeclaredType? Declared;

            internal PlacedMember(Member member, bool typed)
            {
                Member = member;
                Typed = typed;
            }
        }

        /// <summary>One constructor parameter as the walk reads a row's argument under it.</summary>
        internal sealed class PlacedParameter
        {
            internal readonly string Id;
            internal readonly FunctionArgumentTypeInfo Type;

            // Scalar arguments are stored inline, so only aggregate types own rows.
            internal readonly bool StoresRow;

            // The parameter's member view, and whether a type spells it, once
            // a row stores an argument under it.
            internal Member? Member;
            internal bool Typed;

            internal PlacedParameter(string id, FunctionArgumentTypeInfo type)
            {
                Id = id;
                Type = type;
                StoresRow = type.type is MemberKind.Generic || ConstructorArgumentStoresRow(type);
            }
        }

        /// <summary>A declared slot by its types as spelled, so slots built apart from equal types read one environment.</summary>
        private readonly struct SlotKey : IEquatable<SlotKey>
        {
            private readonly TypeBinding concrete;
            private readonly TypeBinding sourced;
            private readonly string? templateClassId;

            internal SlotKey(TypeBinding concrete, TypeBinding sourced, string? templateClassId)
            {
                this.concrete = concrete;
                this.sourced = sourced;
                this.templateClassId = templateClassId;
            }

            public bool Equals(SlotKey other) =>
                SameSpelling(concrete, other.concrete)
                && SameSpelling(sourced, other.sourced)
                && templateClassId == other.templateClassId;

            public override bool Equals(object? obj) => obj is SlotKey other && Equals(other);

            public override int GetHashCode() => HashCode.Combine(concrete, sourced, templateClassId);
        }

        /// <summary>
        /// Whether two bindings are equal and spelled alike: the same tuple
        /// labels, and the same arguments in the same order.
        /// <see cref="TypeBinding.Equals(TypeBinding)"/> reads neither, and a
        /// slot's types keep both.
        /// </summary>
        private static bool SameSpelling(TypeBinding? left, TypeBinding? right)
        {
            if (ReferenceEquals(left, right))
                return true;
            return left is not null && right is not null && left.Equals(right) && SpelledAlike(left, right);
        }

        /// <summary>Whether two equal bindings spell their labels and arguments alike, at every depth.</summary>
        private static bool SpelledAlike(TypeBinding left, TypeBinding right)
        {
            if (ReferenceEquals(left, right))
                return true;
            IReadOnlyList<string>? leftNames = left.Head?.Names;
            IReadOnlyList<string>? rightNames = right.Head?.Names;
            if (!ReferenceEquals(leftNames, rightNames))
            {
                if (leftNames is null || rightNames is null || leftNames.Count != rightNames.Count)
                    return false;
                for (int index = 0; index < leftNames.Count; index++)
                {
                    if (leftNames[index] != rightNames[index])
                        return false;
                }
            }
            Dictionary<string, TypeBinding>? leftArguments = left.BindingMap;
            Dictionary<string, TypeBinding>? rightArguments = right.BindingMap;
            if (ReferenceEquals(leftArguments, rightArguments))
                return true;
            // Equality reads a missing map as an empty one.
            if (leftArguments is null || rightArguments is null)
                return false;
            using Dictionary<string, TypeBinding>.Enumerator others = rightArguments.GetEnumerator();
            foreach (KeyValuePair<string, TypeBinding> pair in leftArguments)
            {
                if (!others.MoveNext() || others.Current.Key != pair.Key || !SpelledAlike(pair.Value, others.Current.Value))
                    return false;
            }
            return true;
        }

        /// <summary>An environment several rows read their members in, with each member's type in it once read.</summary>
        internal sealed class SharedEnv
        {
            internal readonly Dictionary<string, TypeBinding> Bindings;
            private TypeBinding?[]? memberTypes;

            internal SharedEnv(Dictionary<string, TypeBinding> bindings)
            {
                Bindings = bindings;
            }

            /// <summary>The type the surface member at <paramref name="index"/> declares, read in this environment.</summary>
            internal TypeBinding MemberType(int index, int surfaceCount, Member member, DeclaredType declared)
            {
                memberTypes ??= new TypeBinding?[surfaceCount];
                return memberTypes[index] ??= InEnv(member, declared, Bindings);
            }
        }

        /// <summary>A declared slot's environments for a row of one class.</summary>
        internal sealed class SlotEnv
        {
            internal readonly SharedEnv Concrete;

            // Null where the slot leaves one of the row's own params unbound.
            internal readonly SharedEnv? Sourced;
            private TypeBinding? ownSourced;
            private TypeBinding? ownConcrete;
            private NeoTypeSourceOrigin? typeSourceOrigin;
            private NeoTypeSource? typeSource;

            private SlotEnv(SharedEnv concrete, SharedEnv? sourced)
            {
                Concrete = concrete;
                Sourced = sourced;
            }

            internal static SlotEnv Read(NeoClient client, string classId, string[] ownParams, NeoTypeSourcePosition position)
            {
                Dictionary<string, TypeBinding> concrete = ConcreteClassEnv(client, classId, position.Concrete);
                foreach (string paramId in ownParams)
                {
                    if (!concrete.ContainsKey(paramId))
                        return new SlotEnv(new SharedEnv(concrete), null);
                }
                Dictionary<string, TypeBinding> sourced = RowSourcedEnv(
                    client,
                    classId,
                    position.Sourced,
                    ClosedClassId(position.Concrete),
                    id => concrete.TryGetValue(id, out TypeBinding? bound) ? bound : null,
                    position.TemplateClassId);
                return new SlotEnv(new SharedEnv(concrete), new SharedEnv(sourced));
            }

            /// <summary>The typeSource a row in this slot stores under <paramref name="position"/>'s origin.</summary>
            internal NeoTypeSource TypeSource(NeoTypeSourcePosition position, string classId, string[] ownParams)
            {
                // Rows under one binding node share its origin.
                if (typeSource is not null && ReferenceEquals(typeSourceOrigin, position.Origin))
                    return typeSource;
                ownSourced ??= RowOwnType(position.ValueId, classId, ownParams, position.Concrete, Sourced!.Bindings);
                ownConcrete ??= RowOwnType(position.ValueId, classId, ownParams, position.Concrete, Concrete.Bindings);
                typeSource = TypeSourceOf(position.Origin, ownSourced, ownConcrete, position.TemplateClassId);
                typeSourceOrigin = position.Origin;
                return typeSource;
            }
        }

        /// <summary>
        /// Whether a class row reads its members in an empty environment,
        /// whatever its slot: no class on its chain declares a param, and its
        /// position neither spells an argument nor names its source. Such a
        /// row is a binding node only by its placement, and stores no stamp.
        /// </summary>
        private static bool ReadsNoParam(
            NeoClassNode node,
            MemberValueBase row,
            Dictionary<string, TypeBinding>? stored,
            NeoTypeSourcePosition position,
            bool bindingPlacement)
        {
            if (node.DeclaresParam)
                return false;
            // A binding node with no stamp reads the type its previous placement left.
            if (bindingPlacement)
                return stored is not null || row.typeSource is null;
            TypeBinding concrete = position.Concrete;
            bool spellsArgument = concrete.Kind == TypeBindingKind.Closed
                && concrete.Bindings is { Count: > 0 }
                && ClosedClassId(concrete) != node.Id;
            return !spellsArgument && !NamesSource(position.Sourced, position.TemplateClassId);
        }

        /// <summary>
        /// Whether a replay's <paramref name="rows"/> already sit as their
        /// instance <paramref name="root"/> places them. The replay placed
        /// them under a temporary root of the root's class that read no
        /// param, so they do when all three hold. The root reads no param at
        /// <paramref name="position"/>, so it types its rows as the temporary
        /// root did. No row's typeSource names a row, which would be one of
        /// the replay's temporary ones. No stored object or boxed row sits
        /// among them at an id of its own, where its own stamp or type would
        /// type the rows under it.
        /// </summary>
        private static bool SitsAsReplayed(
            NeoClient client,
            MemberValue root,
            NeoTypeSourcePosition position,
            IReadOnlyDictionary<string, MemberValue> rows,
            HashSet<string> footprint)
        {
            if (position.TemplateClassId is not null
                || root.classId is not string classId
                || !ReadsNoParam(
                    client.ResolveClassNode(classId),
                    root,
                    root.genericBindings,
                    position,
                    IsBindingNodePlacement(client, position.Placement)))
            {
                return false;
            }
            foreach (MemberValue row in rows.Values)
            {
                if (row.typeSource?.ValueId is not null)
                    return false;
            }
            foreach (string id in footprint)
            {
                if (id != root.id
                    && !rows.ContainsKey(id)
                    && client.TryGetValue(id, out MemberValue? stored)
                    && (stored is ObjectMemberValue || stored.valueType is not null))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Pushes each row a class row's <c>constructorArgs</c> hold (§12.1):
        /// it sits under its constructor parameter's type, read through the
        /// row's env like a field's. Scalar arguments are stored inline, so
        /// only aggregate types own rows.
        /// </summary>
        private static void PushConstructorArguments(
            NeoClient client,
            NeoClassNode node,
            MemberValueBase row,
            string classId,
            Dictionary<string, TypeBinding> sourcedEnv,
            Dictionary<string, TypeBinding> concreteEnv,
            NeoTypeSourceOrigin? origin,
            string? templateClassId,
            Action<NeoTypeSourcePosition, MemberValueBase> push,
            Func<string, MemberValueBase?> wants)
        {
            if (row is not ObjectMemberValue { constructorArgs: { } arguments, instanceConstructorId: string constructorId } constructed)
                return;
            if (!client.constructors.TryGetValue(constructorId, out ConstructorRecord? constructor))
                throw new InvalidOperationException($"Value \"{constructed.id}\" names missing constructor \"{constructorId}\".");
            if (constructor.classId != classId)
            {
                throw new InvalidOperationException(
                    $"Value \"{constructed.id}\" of class \"{classId}\" names constructor \"{constructorId}\" of class \"{constructor.classId}\".");
            }
            ClassPlacements placements = node.typeSourcePlacements ??= new ClassPlacements(node.Surface.Count);
            PlacedParameter?[] parameters = placements.Parameters(constructor);
            for (int index = 0; index < constructor.argumentTypes.Length; index++)
            {
                FunctionArgumentTypeInfo argument = constructor.argumentTypes[index];
                PlacedParameter? placed = parameters[index];
                if (placed is null || !ReferenceEquals(placed.Type, argument))
                    parameters[index] = placed = new PlacedParameter(NeoClient.ConstructorParameterId(constructor, index), argument);
                string parameterId = placed.Id;
                arguments.TryGetValue(parameterId, out JToken? token);
                if (NeoScript.NeoConstructorOut.Validate(argument, token, parameterId)
                    || token is null || token.Type is JTokenType.Null or JTokenType.Undefined)
                    continue;
                if (!placed.StoresRow)
                    continue;
                if (placed.Member is null)
                {
                    Member view = NeoTypeBindingViews.View(NeoTypeBindings.ArgumentOf(NeoTypeRules.Declared(argument)));
                    placed.Typed = HasTypeBinding(client, view);
                    placed.Member = view;
                }
                if (!placed.Typed)
                    continue;
                Member parameter = placed.Member;
                TypeBinding concrete = SourcedMemberType(client, parameter, concreteEnv);
                if (concrete.Kind != TypeBindingKind.Closed || !ConstructorArgumentStoresRow(concrete.Head!.Type))
                    continue;
                // A row id, or a variant selection naming its row. A selection
                // with no row names only an authored variant.
                if (NeoClient.ConstructorArgumentRowId(token) is not string childId)
                {
                    if (token is JObject && ClosedClassId(concrete) is string variantClassId
                        && NeoReferenceTypes.IsVariantClass(client, variantClassId))
                    {
                        continue;
                    }
                    throw new InvalidOperationException($"Value \"{constructed.id}\" stores constructor argument \"{parameterId}\" inline, but its type stores a row.");
                }
                if (wants(childId) is not MemberValueBase childRow)
                    continue;
                push(
                    new NeoTypeSourcePosition(
                        childId,
                        parameter,
                        SourcedMemberType(client, parameter, sourcedEnv),
                        concrete,
                        origin,
                        DeclaredMemberType(client, parameter),
                        templateClassId),
                    childRow);
            }
        }

        /// <summary>
        /// A row moved from a slot that closed its type keeps that type
        /// (§12.1): its typeSource still names it until this placement
        /// rewrites it.
        /// </summary>
        private static Dictionary<string, TypeBinding>? PreviousPlacementStamp(
            string rowId,
            MemberValueBase row,
            string classId,
            string[] ownParams,
            Func<string, MemberValueBase?> lookup)
        {
            if (row.typeSource is not NeoTypeSource typeSource)
                return null;
            MemberValueBase? target = typeSource.ValueId is string targetId ? lookup(targetId) : null;
            return ResolveTypeSource(rowId, typeSource, target, out _) is TypeBinding type
                ? SpelledStamp(type, classId, ownParams)
                : null;
        }

        /// <summary>A binding node's stamp where its position spells the row's own class.</summary>
        private static Dictionary<string, TypeBinding>? SpelledStamp(TypeBinding concrete, string classId, string[] ownParams)
        {
            if (ownParams.Length == 0 || ClosedClassId(concrete) != classId)
                return null;
            var stamp = new Dictionary<string, TypeBinding>(ownParams.Length, StringComparer.Ordinal);
            foreach (string paramId in ownParams)
            {
                if (concrete.Bindings is null
                    || !concrete.Bindings.TryGetValue(paramId, out TypeBinding? bound)
                    || !IsFullyClosed(bound))
                {
                    return null;
                }
                stamp[paramId] = bound;
            }
            return stamp;
        }

        /// <summary>
        /// The stamp a closed slot naming one of an open row's bases, or an
        /// interface it implements, determines for it (P127 §1.2, P113
        /// §3.6), as a write into that slot stores it. Null where the slot
        /// leaves a param unbound.
        /// </summary>
        private static Dictionary<string, TypeBinding>? DeterminedStamp(NeoClient client, string classId, string[] ownParams, TypeBinding concrete)
        {
            if (ownParams.Length == 0 || ClosedClassId(concrete) == classId || !IsFullyClosed(concrete))
                return null;
            if (NeoReferenceTypes.OpenClassRowType(client, classId, NeoTypeBindings.ToTypeInfo(concrete)) is not { typeArguments: { } arguments })
                return null;
            var stamp = new Dictionary<string, TypeBinding>(ownParams.Length, StringComparer.Ordinal);
            foreach (string paramId in ownParams)
            {
                if (!arguments.TryGetValue(paramId, out TypeInfo? argument))
                    return null;
                TypeBinding bound = NeoTypeBindings.FromTypeInfo(NeoTypeRules.Declared(argument));
                if (!IsFullyClosed(bound))
                    return null;
                stamp[paramId] = bound;
            }
            return stamp;
        }

        /// <summary>A declared-slot class row's own type: its class over its own params, read in <paramref name="env"/>, with the slot's nullability.</summary>
        private static TypeBinding RowOwnType(
            string rowId,
            string classId,
            string[] ownParams,
            TypeBinding slotType,
            Dictionary<string, TypeBinding> env)
        {
            var bindings = new Dictionary<string, TypeBinding>(ownParams.Length, StringComparer.Ordinal);
            foreach (string paramId in ownParams)
            {
                if (!env.TryGetValue(paramId, out TypeBinding? bound))
                    throw new InvalidOperationException($"Value \"{rowId}\" of class \"{classId}\" sits in a slot that leaves param \"{paramId}\" unbound.");
                bindings[paramId] = bound;
            }
            bool required = slotType.Kind != TypeBindingKind.Closed || slotType.Head!.Required;
            return TypeBinding.Closed(new TypeHead(MemberKind.Class, required, classId: classId), bindings);
        }

        private static string? ClosedClassId(TypeBinding type) =>
            type.Kind == TypeBindingKind.Closed && type.Head!.Type == MemberKind.Class ? type.Head.ClassId : null;

        /// <summary>
        /// A declared-slot class row's closed environment: the slot's own
        /// arguments for its class, or the arguments a descendant row takes
        /// through its chain.
        /// </summary>
        private static Dictionary<string, TypeBinding> ConcreteClassEnv(NeoClient client, string classId, TypeBinding concrete)
        {
            var slotArguments = new Dictionary<string, TypeBinding>(StringComparer.Ordinal);
            if (concrete.Kind == TypeBindingKind.Closed && concrete.BindingMap is not null)
                foreach (KeyValuePair<string, TypeBinding> pair in concrete.BindingMap)
                    if (pair.Value.Kind != TypeBindingKind.Definition)
                        slotArguments[pair.Key] = pair.Value;
            if (ClosedClassId(concrete) == classId)
                return ClassSourcedEnv(client, classId, id => slotArguments.TryGetValue(id, out TypeBinding? bound) ? bound : null);
            var env = new Dictionary<string, TypeBinding>(StringComparer.Ordinal);
            IReadOnlyDictionary<string, NeoGenericEnvEntry> resolved = NeoGenericResolution.ResolveInstanceEnv(
                client.ResolveClassInheritanceChain(classId),
                slotArguments,
                client);
            foreach (KeyValuePair<string, NeoGenericEnvEntry> pair in resolved)
            {
                // A param the slot spells reads the slot's argument; the chain
                // restates it over the row's own params.
                if (slotArguments.TryGetValue(pair.Key, out TypeBinding? spelled))
                {
                    env[pair.Key] = spelled;
                    continue;
                }
                if (!pair.Value.IsBound)
                    continue;
                env[pair.Key] = NeoTypeBindings.ArgumentOfEntry(client, pair.Value, resolved);
            }
            // A base param whose binding wraps a forwarded param closes over the chain.
            foreach (string paramId in NeoCollections.Snapshot(env.Keys))
                if (!slotArguments.ContainsKey(paramId))
                    env[paramId] = Substitute(env[paramId], open => env.TryGetValue(open.Param!, out TypeBinding? bound) ? bound : null);
            return env;
        }

        private static void PushEntries(
            NeoClient client,
            MemberValueBase row,
            Member member,
            NeoTypeSourcePosition position,
            Action<NeoTypeSourcePosition, MemberValueBase> push,
            Func<string, IEnumerable<string>> unorderedEntryIds,
            Func<string, MemberValueBase?> wants,
            Action<string, MemberValueBase>? untyped)
        {
            NeoTypeSourcePosition At(string valueId, string placementId, string key) =>
                EntryPosition(client, position, valueId, placementId, key);
            // Each role shares a position: list entries, dictionary keys, or dictionary values.
            NeoTypeSourcePosition? shared = null;
            void Entry(string valueId, string placementId, string key, MemberValueBase entry)
            {
                shared ??= At(valueId, placementId, key);
                if (untyped is not null && IsUntyped(entry))
                    untyped(valueId, entry);
                else
                    push(shared.At(valueId), entry);
            }
            object? value = ContainerValue(row);
            if (member is TupleMember tuple)
            {
                if (value is not string[] elements)
                    return;
                for (int index = 0; index < tuple.elementMemberIds.Length && index < elements.Length; index++)
                    if (elements[index] is string valueId && wants(valueId) is MemberValueBase element)
                        push(At(valueId, tuple.elementMemberIds[index], index.ToString(System.Globalization.CultureInfo.InvariantCulture)), element);
                return;
            }
            if (member is DictionaryMember dictionary)
            {
                if (value is not Dictionary<string, string> entries)
                    return;
                if (dictionary.keyMemberId is string keyId)
                {
                    foreach (string id in entries.Keys)
                        if (wants(id) is MemberValueBase key)
                            Entry(id, keyId, "0", key);
                    shared = null;
                }
                foreach (string valueId in entries.Values)
                    if (wants(valueId) is MemberValueBase entry)
                        Entry(valueId, dictionary.entryMemberId, "1", entry);
                return;
            }
            if (member is not ListMember list)
                return;
            IEnumerable<string> ids = list.ListKind == NeoListKind.Unordered
                ? unorderedEntryIds(position.ValueId)
                : value as string[] ?? Array.Empty<string>();
            foreach (string valueId in ids)
                if (valueId is not null && wants(valueId) is MemberValueBase entry)
                    Entry(valueId, list.entryMemberId, "0", entry);
        }

        /// <summary>The position of entry <paramref name="valueId"/> at <paramref name="key"/> of the container at <paramref name="position"/>.</summary>
        private static NeoTypeSourcePosition EntryPosition(
            NeoClient client,
            NeoTypeSourcePosition position,
            string valueId,
            string placementId,
            string key)
        {
            if (!client.TryGetMember(placementId, out Member? placement))
                throw new InvalidOperationException($"Container \"{position.ValueId}\" names missing member \"{placementId}\".");
            return new NeoTypeSourcePosition(
                valueId,
                placement,
                SourcedEntryType(position.Sourced, key),
                SourcedEntryType(position.Concrete, key),
                position.Origin,
                DeclaredEntryType(position.Declared, key),
                position.TemplateClassId);
        }

        /// <summary>The declared type at <paramref name="key"/> inside <paramref name="declared"/>; a parameter's is itself.</summary>
        private static TypeBinding DeclaredEntryType(TypeBinding declared, string key)
        {
            if (declared.Kind != TypeBindingKind.Closed)
                return declared;
            if (declared.Bindings is null
                || !declared.Bindings.TryGetValue(key, out TypeBinding? entry)
                || entry.Kind == TypeBindingKind.Definition)
            {
                return ClosedUnknown;
            }
            return entry;
        }

        // ------------------------------------------------------------------
        // Requirements: apply and judge.
        // ------------------------------------------------------------------

        /// <summary>Writes one placed row's class, stamp and typeSource as its placement requires.</summary>
        internal static void Apply(NeoTypeSourceRequirement placed)
        {
            MemberValueBase row = placed.Row;
            // A binding node always stores its class (§12.1).
            if (placed.BindingClassId is not null)
                row.classId = placed.BindingClassId;
            var stamped = row as MemberValue;
            if (placed.StampParams is null || placed.StampParams.Length == 0)
            {
                if (stamped is not null)
                    stamped.genericBindings = null;
            }
            else if (stamped?.genericBindings is null)
            {
                Dictionary<string, TypeBinding>? stamp = placed.SpelledStamp;
                if (stamp is null || stamped is null)
                    throw new InvalidOperationException($"Binding node \"{placed.RowId}\" stores no stamp, and its slot doesn't spell one.");
                stamped.genericBindings = stamp;
            }
            if (!Equals(row.typeSource, placed.TypeSource))
                row.typeSource = placed.TypeSource;
        }

        /// <summary>The placement rule's refusal for one placed row, or null (§12.2).</summary>
        internal static string? Violation(NeoTypeSourceRequirement placed)
        {
            MemberValueBase row = placed.Row;
            string label = $"Value \"{placed.RowId}\"";
            if (placed.BindingClassId is not null && row.classId is null)
                return $"{label} is a binding node and stores no classId.";
            Dictionary<string, TypeBinding>? stamp = (row as MemberValue)?.genericBindings;
            string[]? stampParams = placed.StampParams;
            if (stampParams is null || stampParams.Length == 0)
            {
                if (stamp is not null)
                {
                    return stampParams is null
                        ? $"{label} stores a stamp but isn't a binding node."
                        : $"{label} stores a stamp, but its class closes no type parameter.";
                }
            }
            else
            {
                if (stamp is null)
                    return $"{label} is a binding node and stores no stamp.";
                string stampedKeys = string.Join(", ", NeoCollections.SortedKeys(stamp.Keys));
                string paramKeys = string.Join(", ", NeoCollections.SortedKeys(stampParams));
                if (stampedKeys != paramKeys)
                    return $"{label} stamps [{stampedKeys}], but its class closes [{paramKeys}].";
            }
            NeoTypeSource? stored = row.typeSource;
            NeoTypeSource? expected = placed.TypeSource;
            if (expected is null)
                return stored is null ? null : $"{label} stores typeSource, but its declared type names no type parameter.";
            if (stored is null)
                return $"{label} stores no typeSource, but its declared type names a type parameter.";
            if (stored.Type is not null && stored.ValueId is null && HasOpenArm(stored.Type))
            {
                // Only a member default's descendants are templates.
                if (placed.Position?.TemplateClassId is not string template)
                    return $"{label} typeSource.type is open but names no valueId outside a member default.";
                if (ForeignOpenParam(stored.Type, template) is string foreign)
                    return $"{label} typeSource.type names param \"{foreign}\" of another class, but its template default belongs to class \"{template}\".";
            }
            if (stored.ValueId is null && expected.ValueId is not null)
                return $"{label} typeSource names no row, but its placement reads it from \"{expected.ValueId}\".";
            if (stored.ValueId is not null && expected.ValueId is null)
                return $"{label} typeSource names \"{stored.ValueId}\", but its placement closes its type.";
            if (stored.ValueId != expected.ValueId)
                return $"{label} typeSource names \"{stored.ValueId}\", but its nearest binding node or box row is \"{expected.ValueId}\".";
            if (expected.Path is not null)
            {
                if (stored.Path is null)
                    return $"{label} typeSource stores a type where its placement derives path {PathJson(expected.Path)}.";
                if (!NeoTypeSource.SamePath(stored.Path, expected.Path))
                    return $"{label} typeSource.path {PathJson(stored.Path)} is stale; its placement derives {PathJson(expected.Path)}.";
                return null;
            }
            if (stored.Type is null)
                return $"{label} typeSource stores a path where its placement derives a type.";
            if (!stored.Type.Equals(expected.Type))
                return $"{label} typeSource.type is stale; its placement derives {Key(expected.Type!)}.";
            return null;
        }

        /// <summary>
        /// <paramref name="path"/> as <see cref="JsonConvert"/> writes it
        /// under Newtonsoft's default settings. A key of printable ASCII other
        /// than a quote or a backslash needs no escaping, so a path of such
        /// keys skips the serializer.
        /// </summary>
        internal static string PathJson(IReadOnlyList<string> path)
        {
            foreach (string key in path)
                if (!IsPlainKey(key))
                    return JsonConvert.SerializeObject(path);
            return path.Count == 0 ? "[]" : "[\"" + string.Join("\",\"", path) + "\"]";
        }

        /// <summary>The keys of <paramref name="json"/> where <see cref="PathJson"/> writes it without the serializer, or null.</summary>
        internal static string[]? PlainPath(string json)
        {
            if (json == "[]")
                return Array.Empty<string>();
            if (json.Length < 4 || !json.StartsWith("[\"", StringComparison.Ordinal) || !json.EndsWith("\"]", StringComparison.Ordinal))
                return null;
            string[] keys = json.Substring(2, json.Length - 4).Split(new[] { "\",\"" }, StringSplitOptions.None);
            foreach (string key in keys)
                if (!IsPlainKey(key))
                    return null;
            return keys;
        }

        private static bool IsPlainKey(string? key)
        {
            if (key is null)
                return false;
            foreach (char c in key)
                if (c < ' ' || c > '~' || c == '"' || c == '\\')
                    return false;
            return true;
        }

        /// <summary>The first param <paramref name="type"/> leaves open that isn't class <paramref name="classId"/>'s, or null.</summary>
        private static string? ForeignOpenParam(TypeBinding type, string classId)
        {
            string? foreign = null;
            Substitute(type, open =>
            {
                bool owned = open.Definition!.Type == MemberKind.Class && open.Definition.ClassId == classId;
                if (!owned && foreign is null)
                    foreign = open.Param;
                return null;
            });
            return foreign;
        }

        /// <summary>A binding's canonical JSON, its keys sorted and its tuple labels kept: the server's <c>typeBindingSpellingKey</c>, for messages.</summary>
        internal static string Key(TypeBinding binding) => Canonical(binding, labels: true);

        /// <summary>
        /// <see cref="Key"/> without a tuple head's labels: the type a binding
        /// names, byte-identical to the web's <c>typeBindingKey</c>.
        /// </summary>
        internal static string TypeKey(TypeBinding binding) => Canonical(binding, labels: false);

        private static string Canonical(TypeBinding binding, bool labels)
        {
            var writer = new JTokenWriter();
            TypeBindings.Write(writer, binding);
            return Canonical(writer.Token!, labels);
        }

        private static string Canonical(JToken token, bool labels)
        {
            switch (token)
            {
                case JObject obj:
                    bool unlabeled = !labels && obj["type"] is JValue { Type: JTokenType.Integer } type
                        && type.Value<int>() == (int)MemberKind.Tuple;
                    var fields = new List<string>(obj.Count);
                    foreach (var property in NeoSemanticJson.SortedProperties(obj))
                        if (property.Value.Type != JTokenType.Undefined && (!unlabeled || property.Name != "names"))
                            fields.Add(NeoJsonString.Quote(property.Name) + ":" + Canonical(property.Value, labels));
                    return "{" + string.Join(",", fields) + "}";
                case JArray array:
                    var items = new string[array.Count];
                    for (int i = 0; i < items.Length; i++)
                        items[i] = Canonical(array[i], labels);
                    return "[" + string.Join(",", items) + "]";
                case JValue { Type: JTokenType.String } text:
                    return NeoJsonString.Quote((string)text.Value!);
                default:
                    return token.ToString(Formatting.None);
            }
        }

        // ------------------------------------------------------------------
        // Readers: one hop, never an owner climb.
        // ------------------------------------------------------------------

        /// <summary>
        /// A placed row's type, read from the row alone: its typeSource
        /// (following a pointer one hop through <paramref name="lookup"/>), or
        /// its member's own type when that names no parameter. A template
        /// row's type stays open over its owning class's params.
        /// </summary>
        internal static TypeBinding PlacedRowType(
            NeoClient client,
            string rowId,
            MemberValueBase row,
            Member member,
            Func<string, MemberValueBase?> lookup)
        {
            NeoTypeSource? typeSource = row.typeSource;
            if (typeSource is null)
            {
                // The memoized declared type is the member's own type when it
                // names no param, without rebuilding it on every read.
                DeclaredType declared = Declared(client, member);
                if (declared.namesParam)
                    throw new InvalidOperationException($"Value \"{rowId}\" under member \"{member.id}\" is missing typeSource.");
                return declared.type;
            }
            return TypeSourceType(rowId, typeSource, typeSource.ValueId is string targetId ? lookup(targetId) : null);
        }

        /// <summary>The type <paramref name="typeSource"/> resolves to, given the row it names. A type with no row needs no target.</summary>
        internal static TypeBinding TypeSourceType(string rowId, NeoTypeSource typeSource, MemberValueBase? target)
            => ResolveTypeSource(rowId, typeSource, target, out string? refusal)
                ?? throw new InvalidOperationException(refusal);

        /// <summary><see cref="TypeSourceType"/>, or null with why <paramref name="typeSource"/> doesn't resolve.</summary>
        private static TypeBinding? ResolveTypeSource(string rowId, NeoTypeSource typeSource, MemberValueBase? target, out string? refusal)
        {
            refusal = null;
            if (typeSource.Type is not null && typeSource.ValueId is null)
                return typeSource.Type;
            string targetId = typeSource.ValueId!;
            if (target is null)
            {
                refusal = $"Value \"{rowId}\" typeSource names missing row \"{targetId}\".";
                return null;
            }
            Dictionary<string, TypeBinding>? stamp = (target as MemberValue)?.genericBindings;
            if (typeSource.Path is not null)
            {
                TypeBinding? bound = BindingAtPath(stamp, target.valueType, typeSource.Path);
                if (bound is null)
                    refusal = $"Value \"{rowId}\" typeSource.path {PathJson(typeSource.Path)} isn't bound by its target.";
                return bound;
            }
            if (stamp is null)
            {
                refusal = $"Value \"{rowId}\" typeSource names row \"{targetId}\", which stores no stamp.";
                return null;
            }
            string? unstamped = null;
            TypeBinding type = Substitute(typeSource.Type!, open =>
            {
                if (stamp.TryGetValue(open.Param!, out TypeBinding? bound))
                    return bound;
                unstamped ??= open.Param;
                return null;
            });
            if (unstamped is null)
                return type;
            refusal = $"Value \"{rowId}\" typeSource.type names param \"{unstamped}\", which row \"{targetId}\" doesn't stamp.";
            return null;
        }

        /// <summary>The closed type <paramref name="typeSource"/> resolves to, or null while its target is missing or leaves a param unbound.</summary>
        internal static TypeBinding? TryTypeSourceType(NeoTypeSource typeSource, Func<string, MemberValueBase?> lookup)
        {
            if (typeSource.Type is not null && typeSource.ValueId is null)
                return typeSource.Type;
            if (lookup(typeSource.ValueId!) is not { } target)
                return null;
            Dictionary<string, TypeBinding>? stamp = (target as MemberValue)?.genericBindings;
            TypeBinding? type = typeSource.Path is not null
                ? BindingAtPath(stamp, target.valueType, typeSource.Path)
                : stamp is null ? null
                : Substitute(typeSource.Type!, open => stamp.TryGetValue(open.Param!, out TypeBinding? bound) ? bound : null);
            return type is not null && IsFullyClosed(type) ? TypeBindings.WithoutNames(type) : null;
        }

        /// <summary>A stamp binds a path's first key; a box's <c>valueType</c> is its root.</summary>
        private static TypeBinding? BindingAtPath(
            IReadOnlyDictionary<string, TypeBinding>? stamp,
            TypeBinding? valueType,
            IReadOnlyList<string> path)
        {
            TypeBinding? binding;
            int start;
            if (stamp is null)
            {
                binding = valueType;
                start = 0;
            }
            else
            {
                binding = path.Count > 0 && stamp.TryGetValue(path[0], out TypeBinding? bound) ? bound : null;
                start = 1;
            }
            for (int index = start; index < path.Count && binding is not null; index++)
            {
                TypeBinding? inner = binding.Kind == TypeBindingKind.Closed && binding.Bindings is not null
                    && binding.Bindings.TryGetValue(path[index], out TypeBinding? found)
                    ? found
                    : null;
                binding = inner?.Kind == TypeBindingKind.Definition ? null : inner;
            }
            return binding;
        }

        /// <summary>A class row's environment from its typeSource alone, including constructor arguments with no member.</summary>
        internal static IReadOnlyDictionary<string, NeoGenericEnvEntry> TypeSourcedClassRowEnv(
            NeoClient client, MemberValue row, string classId)
        {
            // Resolve the source on every read so a changed placement or
            // rebound source is visible. Only the projection is schema-local.
            var concrete = RowSource(client, row);
            var node = client.ResolveClassNode(classId);
            if (concrete.Equals(node.LastSourceEnvironment.Source))
                return node.LastSourceEnvironment.Environment;
            var env = NeoGenericResolution.EnvFromStamp(client, ClosedOnly(ConcreteClassEnv(client, classId, concrete)));
            node.LastSourceEnvironment = (concrete, env);
            return env;
        }

        internal static Dictionary<string, TypeBinding> TypeSourcedClassRowStamp(
            NeoClient client, MemberValue row, string classId) =>
            ClosedOnly(ConcreteClassEnv(client, classId, RowSource(client, row)));

        private static TypeBinding RowSource(NeoClient client, MemberValue row)
        {
            NeoTypeSource source = row.typeSource
                ?? throw new InvalidOperationException($"Value \"{row.id}\" stores no typeSource.");
            MemberValue? target = source.ValueId is string id && client.TryGetValue(id, out MemberValue? found) ? found : null;
            return TypeSourceType(row.id, source, target);
        }

        /// <summary>
        /// The closed bindings a placed row's members read in, as a stamp: a
        /// class row's params from its stamp or type, and a container's from
        /// matching its member's declared type against its resolved type.
        /// A param a template row leaves open is left out.
        /// </summary>
        internal static Dictionary<string, TypeBinding> PlacedRowStamp(
            NeoClient client,
            string rowId,
            MemberValueBase row,
            Member member,
            Func<string, MemberValueBase?> lookup)
        {
            string? classId = row.classId ?? (member as ClassMember)?.DeclaredClassId;
            if (classId is not null && (row as MemberValue)?.genericBindings is { } stamp)
                return ClosedOnly(ClassSourcedEnv(client, classId, id => stamp.TryGetValue(id, out TypeBinding? bound) ? bound : null));
            TypeBinding type = PlacedRowType(client, rowId, row, member, lookup);
            if (classId is not null)
                return ClosedOnly(ConcreteClassEnv(client, classId, type));
            var env = new Dictionary<string, TypeBinding>(StringComparer.Ordinal);
            MatchDeclared(rowId, DeclaredMemberType(client, member), type, env);
            return ClosedOnly(env);
        }

        /// <summary>
        /// The closed bindings <paramref name="row"/>'s own members read in,
        /// from its record alone (§12.1): a stamp, a typeSource one hop away,
        /// a class that has no params of its own, or a container whose
        /// declared type names none. Throws for a row that needs a typeSource
        /// and stores none.
        /// </summary>
        internal static Dictionary<string, TypeBinding> OwnStamp(
            NeoClient client,
            string rowId,
            MemberValueBase row,
            Member member,
            Func<string, MemberValueBase?> lookup)
        {
            if (row.typeSource is not null)
                return PlacedRowStamp(client, rowId, row, member, lookup);
            RequireUnsourced(client, rowId, row, member);
            string? classId = row.classId ?? (member as ClassMember)?.DeclaredClassId;
            if (classId is null)
                return new Dictionary<string, TypeBinding>(StringComparer.Ordinal);
            Dictionary<string, TypeBinding>? own = (row as MemberValue)?.genericBindings;
            return ClosedOnly(ClassSourcedEnv(client, classId, id => own is not null && own.TryGetValue(id, out TypeBinding? bound) ? bound : null));
        }

        /// <summary>
        /// Refuses a row with no typeSource whose type its record must hold
        /// (§12.1): a class row with params of its own and no stamp, or a
        /// container whose declared type names a param.
        /// </summary>
        private static void RequireUnsourced(NeoClient client, string rowId, MemberValueBase row, Member member)
        {
            // A null slot holds nothing a type parameter types.
            if (ContainerValue(row) is null)
                return;
            // A row two unplaced slots share keeps the placement of the slot
            // that made it; read through the other, the reader's environment
            // types it (P127 §8.1).
            if (client.IsSharedValue(rowId))
                return;
            Member declared = SchemaMember(client, member);
            string? classId = row.classId ?? (declared as ClassMember)?.DeclaredClassId;
            if (classId is not null)
            {
                if ((row as MemberValue)?.genericBindings is not null)
                    return;
                IList<NeoSchemaClass> chain = client.ResolveClassInheritanceChain(classId);
                if (chain.Count > 0 && chain[0].genericParams is { Count: > 0 })
                    throw new InvalidOperationException($"Class row \"{rowId}\" under member \"{declared.id}\" stores neither a stamp nor a typeSource.");
                return;
            }
            if (declared is ListMember or DictionaryMember or TupleMember
                && HasTypeBinding(client, declared)
                && HasOpenArm(DeclaredMemberType(client, declared)))
            {
                throw new InvalidOperationException($"Value \"{rowId}\" under member \"{declared.id}\" is missing typeSource.");
            }
        }

        /// <summary>The stamp of the binding node <paramref name="row"/>'s typeSource names, one hop away, or null.</summary>
        internal static Dictionary<string, TypeBinding>? OriginStamp(NeoClient client, MemberValueBase row) =>
            row.typeSource?.ValueId is string originId && client.TryGetValue(originId, out MemberValue? origin)
                ? origin.genericBindings
                : null;

        /// <summary>
        /// The first reason a stored typeSource doesn't fit its target, or
        /// null (§12.2): the target holds a binding, a path stays inside it,
        /// and a type names only the target's stamped class's params.
        /// </summary>
        internal static string? TargetViolation(string rowId, NeoTypeSource typeSource, MemberValueBase? target)
        {
            string label = $"Value \"{rowId}\" typeSource";
            if (typeSource.ValueId is null)
                return null;
            if (target is null)
                return $"{label} names missing row \"{typeSource.ValueId}\".";
            Dictionary<string, TypeBinding>? stamp = (target as MemberValue)?.genericBindings;
            TypeBinding? box = target.valueType;
            if (stamp is null && box is null)
                return $"{label} names row \"{typeSource.ValueId}\", which holds no stamp or valueType.";
            if (typeSource.Path is not null)
            {
                return BindingAtPath(stamp, box, typeSource.Path) is null
                    ? $"{label}.path {PathJson(typeSource.Path)} isn't bound by row \"{typeSource.ValueId}\"."
                    : null;
            }
            if (box is not null)
                return $"{label}.type names box row \"{typeSource.ValueId}\", which stamps no params.";
            string? foreign = null;
            Substitute(typeSource.Type!, open =>
            {
                bool owned = open.Definition!.Type == MemberKind.Class
                    && open.Definition.ClassId == target.classId
                    && stamp!.ContainsKey(open.Param!);
                if (!owned && foreign is null)
                    foreign = open.Param;
                return null;
            });
            return foreign is null ? null : $"{label}.type names param \"{foreign}\", which row \"{typeSource.ValueId}\" doesn't stamp.";
        }

        /// <summary>Binds each param <paramref name="declared"/> names to the part of <paramref name="type"/> it matches.</summary>
        private static void MatchDeclared(string rowId, TypeBinding declared, TypeBinding type, Dictionary<string, TypeBinding> env)
        {
            if (declared.Kind == TypeBindingKind.Open)
            {
                env[declared.Param!] = type;
                return;
            }
            if (type.Kind != TypeBindingKind.Closed)
                throw new InvalidOperationException($"Value \"{rowId}\" resolves to an open type where its member declares {Key(declared)}.");
            if (declared.BindingMap is null)
                return;
            foreach (KeyValuePair<string, TypeBinding> pair in declared.BindingMap)
            {
                if (pair.Value.Kind == TypeBindingKind.Definition)
                    continue;
                if (type.Bindings is null
                    || !type.Bindings.TryGetValue(pair.Key, out TypeBinding? matched)
                    || matched.Kind == TypeBindingKind.Definition)
                {
                    throw new InvalidOperationException($"Value \"{rowId}\" resolves to a type that binds no '{pair.Key}' where its member declares one.");
                }
                MatchDeclared(rowId, pair.Value, matched, env);
            }
        }

        private static Dictionary<string, TypeBinding> ClosedOnly(Dictionary<string, TypeBinding> env)
        {
            List<string>? open = null;
            foreach (KeyValuePair<string, TypeBinding> pair in env)
                if (!IsFullyClosed(pair.Value))
                    (open ??= new List<string>()).Add(pair.Key);
            if (open is not null)
                foreach (string paramId in open)
                    env.Remove(paramId);
            return env;
        }

        /// <summary>
        /// The stamp a container row's entries (or a class row's fields) read
        /// in: its own stamp, or the bindings its typeSource resolves to,
        /// one hop away. Null when its declarations close its type or the
        /// bindings close nothing, so the caller's environment stands; throws
        /// for a row that needs a typeSource and stores none. Cached on the
        /// row per member.
        /// </summary>
        internal static IReadOnlyDictionary<string, TypeBinding>? EntryStamp(NeoClient client, MemberValueBase? row, Member member)
        {
            if (row is null)
                return null;
            if ((row as MemberValue)?.genericBindings is { } stamp)
                return stamp;
            if (row.placedStamp is { } cached && cached.memberId == member.id)
                return cached.stamp;
            string rowId = (row as MemberValue)?.id ?? member.id;
            IReadOnlyDictionary<string, TypeBinding>? result = null;
            if (row.typeSource is null)
            {
                RequireUnsourced(client, rowId, row, member);
            }
            else
            {
                Dictionary<string, TypeBinding> placed = PlacedRowStamp(
                    client,
                    rowId,
                    row,
                    member,
                    id => client.TryGetValue(id, out MemberValue? target) ? target : null);
                result = placed.Count == 0 ? null : placed;
            }
            row.placedStamp = (member.id, result);
            return result;
        }

        // ------------------------------------------------------------------
        // Writers: place what a write creates, top-down from where it sits.
        // ------------------------------------------------------------------

        /// <summary>
        /// A stored row's position, read from the row alone: a binding node
        /// owns its own type, a row with a typeSource reads it one hop away,
        /// and any other row's declarations close its type. The compose
        /// <c>placedRowTypeSourcePosition</c>; never climbs owners.
        /// </summary>
        internal static NeoTypeSourcePosition? PlacedRowPosition(
            NeoClient client,
            string rowId,
            MemberValueBase row,
            Member member,
            Func<string, MemberValueBase?> lookup)
        {
            if ((row as MemberValue)?.genericBindings is not null)
                return OwnerlessPosition(rowId);
            Member placement = SchemaMember(client, member);
            if (row.typeSource is NeoTypeSource typeSource)
            {
                MemberValueBase? target = typeSource.ValueId is string targetId ? lookup(targetId) : null;
                NeoTypeSourceOrigin? origin = typeSource.ValueId is string originId
                    ? new NeoTypeSourceOrigin(originId, target?.classId)
                    : null;
                TypeBinding concrete = TypeSourceType(rowId, typeSource, target);
                return new NeoTypeSourcePosition(
                    rowId,
                    placement,
                    typeSource.Path is not null ? SourcePathType(typeSource.Path) : SourcedOverOrigin(typeSource.Type!, origin),
                    concrete,
                    origin,
                    DeclaredMemberType(client, placement),
                    origin is null ? TemplateClassOf(concrete) : null);
            }
            if (row.classId is not null && IsBindingNodePlacement(client, placement))
                return OwnerlessPosition(rowId);
            if (!HasTypeBinding(client, placement))
                return null;
            // A slot whose type names no param placed this shared row. Read
            // through one that does, the reader's member types it (P127 §8.1).
            if (client.IsSharedValue(rowId) && Declared(client, placement).namesParam && !Declared(client, member).namesParam)
                placement = member;
            TypeBinding type = PlacedRowType(client, rowId, row, placement, lookup);
            return new NeoTypeSourcePosition(rowId, placement, type, type, null, DeclaredMemberType(client, placement), null);
        }

        /// <summary>The schema declaration a node's member stands for: a substituted member keeps its slot's id.</summary>
        private static Member SchemaMember(NeoClient client, Member member) =>
            !string.IsNullOrEmpty(member.id) && client.TryGetMember(member.id, out Member? declared) ? declared : member;

        /// <summary>A stored <c>typeSource.type</c> read back as its source's binding paths.</summary>
        private static TypeBinding SourcedOverOrigin(TypeBinding type, NeoTypeSourceOrigin? origin)
        {
            if (origin?.ClassId is not string classId)
                return type;
            return Substitute(type, open =>
                open.Definition!.Type == MemberKind.Class && open.Definition.ClassId == classId
                    ? SourcePathType(new[] { open.Param! })
                    : null);
        }

        /// <summary>The class whose params a template row's type leaves open, or null for a closed type.</summary>
        private static string? TemplateClassOf(TypeBinding type)
        {
            if (type.Kind == TypeBindingKind.Open)
                return type.Definition!.ClassId;
            if (type.BindingMap is not null)
                foreach (KeyValuePair<string, TypeBinding> pair in type.BindingMap)
                    if (pair.Value.Kind != TypeBindingKind.Definition && TemplateClassOf(pair.Value) is string classId)
                        return classId;
            return null;
        }

        /// <summary>
        /// The position of <paramref name="childId"/> under
        /// <paramref name="parent"/>, derived as the walk derives a child's:
        /// one hop through the parent's stamp or typeSource. Every entry of a
        /// list or dictionary shares one position, so a pending collection
        /// that doesn't hold its new entry yet still places it; any other
        /// parent's value must already hold the child. Null where no type
        /// spells the child. The compose <c>childTypeSourcePosition</c>.
        /// </summary>
        internal static NeoTypeSourcePosition? ChildPosition(
            NeoClient client,
            string childId,
            string parentId,
            MemberValueBase parent,
            Member parentMember,
            Func<string, MemberValueBase?> lookup)
        {
            if (PlacedRowPosition(client, parentId, parent, parentMember, lookup) is not NeoTypeSourcePosition position)
                return null;
            if (parent.valueType is null && parent.classId is null)
            {
                Member container = TypedMember(position.Placement, position.Concrete);
                if (container is ListMember list)
                    return EntryPosition(client, position, childId, list.entryMemberId, "0");
                if (container is DictionaryMember dictionary)
                {
                    if (dictionary.keyMemberId is string keyId && ContainerValue(parent) is Dictionary<string, string> pairs
                        && pairs.ContainsKey(childId))
                        return EntryPosition(client, position, childId, keyId, "0");
                    return EntryPosition(client, position, childId, dictionary.entryMemberId, "1");
                }
            }
            NeoTypeSourcePosition? found = null;
            string[] only = { childId };
            // A write links the child into the parent's value; its
            // constructor arguments are other rows.
            Place(
                client,
                parent,
                position,
                null,
                (child, _) => found ??= child.ValueId == childId ? child : null,
                _ => only,
                id => id == childId ? parent : null,
                false);
            return found;
        }

        /// <summary>
        /// The typeSource entry <paramref name="entry"/>, which no store
        /// holds, would take in <paramref name="collection"/>, such as a
        /// probed Set entry's. Null where its placement stores none.
        /// </summary>
        internal static NeoTypeSource? EntryTypeSource(NeoClient client, MemberValue collection, Member collectionMember, MemberValue entry)
        {
            Func<string, MemberValueBase?> lookup = id => client.TryGetValue(id, out MemberValue? row) ? row : null;
            if (ChildPosition(client, entry.id, collection.id, collection, collectionMember, lookup) is not NeoTypeSourcePosition position)
                return null;
            NeoTypeSource? typeSource = null;
            Place(
                client,
                entry,
                position,
                placed => typeSource = ReferenceEquals(placed.Row, entry) ? placed.TypeSource : typeSource,
                (_, _) => { },
                _ => Array.Empty<string>(),
                _ => null,
                false);
            return typeSource;
        }

        /// <summary>
        /// Places the rows a write just created under
        /// <paramref name="parent"/>, which already links
        /// <paramref name="childId"/>, as the compose
        /// <c>placeCreatedTypeSources</c> does: from the child's position, top
        /// down through every row under it. A committed row whose placement
        /// changes, such as one an import moved, is staged silently.
        /// </summary>
        /// <param name="moved">Whether the row left another slot of the save, where every row under it was placed.</param>
        internal static void PlaceCreatedUnder(
            NeoClient client,
            NeoWritePlan plan,
            string parentId,
            MemberValueBase parent,
            Member parentMember,
            string childId,
            bool placed = false,
            bool moved = false)
        {
            MemberValue? child = plan.Resolve(childId);
            if (child is not (ObjectMemberValue or ArrayMemberValue))
                return;
            client.ForgetSharedMember(childId);
            var graph = new PlanGraph(client, plan);
            var position = ChildPosition(client, childId, parentId, parent, parentMember, graph.Row);
            if (position is null)
                return;

            // Moving a class keeps every descendant id. When its destination
            // supplies no type arguments either, the subtree already has the
            // placement its constructor, clone or previous slot gave it.
            if ((moved || plan.CheckedSessionMove?.id == childId && plan.PromotedRows is not null)
                && child is ObjectMemberValue
                {
                    classId: string classId, typeSource: null,
                    genericBindings: null, valueType: null
                } && position.TemplateClassId is null
                && ReadsNoParam(client.ResolveClassNode(classId), child, null, position,
                    IsBindingNodePlacement(client, position.Placement)))
            {
                if (NeoClient.VerifiesReplayShortcuts)
                    Walk(client, graph, position, VerifyUnchangedPlacement);
                return;
            }
            if (placed)
            {
                bool changes = false;
                Place(client, child, position, root => changes = Changes(root), (_, _) => { },
                    _ => Array.Empty<string>(), _ => null, false);
                if (!changes)
                    return;
            }
            Walk(client, graph, position, graph.Apply);
        }

        /// <summary>
        /// Places the rows a write just created at <paramref name="childId"/>,
        /// from the stored placement of the parent the write linked it under,
        /// one hop away: a member or static root's declarations close its
        /// type, and a row no owner holds is ownerless.
        /// </summary>
        /// <param name="placed">Whether the row had a placement, which its new one can leave as it is.</param>
        internal static void PlaceCreated(NeoClient client, NeoWritePlan plan, NeoValueOwnership ownership, string childId, bool placed = false)
        {
            if (plan.Resolve(ownership, childId) is not (ObjectMemberValue or ArrayMemberValue))
                return;
            using (client.ReadCandidate(plan))
            {
                if (!client.TryFindOwnedParent(ownership, childId, out string? parentId, out NeoValueOwnership parentOwnership))
                {
                    PlaceOwnerless(client, plan, childId);
                    return;
                }
                if (RootMemberId(parentId, "member:") is string memberId)
                {
                    PlaceCreatedRoot(client, plan, childId, client.members[memberId], declaringClassId: null);
                    return;
                }
                if (RootMemberId(parentId, "static:") is string staticId)
                {
                    PlaceCreatedRoot(client, plan, childId, client.members[staticId], client.SchemaOwnerClassId(staticId));
                    return;
                }
                MemberValue parent = plan.Resolve(parentOwnership, parentId)
                    ?? throw new InvalidOperationException($"Created row \"{childId}\" names missing parent \"{parentId}\".");
                Member? parentMember = client.TryInferMemberForValueId(parentId, out Member? inferred)
                    ? inferred
                    : parent.classId is string classId ? NeoGeneratedTypesSupport.UnplacedClassMember(client, classId, null, parent) : null;
                if (parentMember is null)
                    throw new InvalidOperationException($"Created row \"{childId}\" sits under \"{parentId}\", whose member is unknown.");
                PlaceCreatedUnder(client, plan, parentId, parent, parentMember, childId, placed);
            }
        }

        // An in-place replacement retains its slot's typeSource even when a sparse
        // parent omits that field. Place its new descendants from the retained
        // type, or from the slot's declared type where that names no param.
        internal static void PlaceReplaced(NeoClient client, NeoWritePlan plan, NeoValueOwnership ownership, MemberValue row, Member? member)
        {
            if (member is null || row.typeSource is null && (row is not ArrayMemberValue and not ObjectMemberValue { classId: null }
                || Declared(client, SchemaMember(client, member)).namesParam))
            {
                PlaceCreated(client, plan, ownership, row.id);
                return;
            }
            var graph = new PlanGraph(client, plan);
            Walk(client, graph, PlacedRowPosition(client, row.id, row, member, graph.Row), graph.Apply);
        }

        /// <summary>Places a created row no member holds, such as a NeoScript local's entry: a binding node.</summary>
        internal static void PlaceOwnerless(NeoClient client, NeoWritePlan plan, string rowId)
        {
            var graph = new PlanGraph(client, plan);
            Walk(client, graph, OwnerlessPosition(rowId), graph.Apply);
        }

        /// <summary>
        /// Places shared row <paramref name="rowId"/> from the slot that still
        /// holds it once another let go. What it holds reads its type through
        /// it, so an unchanged row ends the walk.
        /// </summary>
        internal static void PlaceHeld(NeoClient client, NeoWritePlan plan, string rowId)
        {
            if (plan.TryGetOwnership(rowId, out NeoValueOwnership ownership))
                PlaceCreated(client, plan, ownership, rowId, placed: true);
        }

        /// <summary>
        /// Places a row its slot let go of. The box or object its source named
        /// can go with it, so the row stores its closed type instead: its
        /// <paramref name="member"/>'s, or the source's where that names a param.
        /// </summary>
        internal static void PlaceRetained(NeoClient client, NeoWritePlan plan, string rowId, Member member)
        {
            Member placement = SchemaMember(client, member);
            DeclaredType declared = Declared(client, placement);
            var graph = new PlanGraph(client, plan);
            TypeBinding? type = !declared.namesParam ? declared.type
                : graph.Row(rowId)?.typeSource is { } source ? TryTypeSourceType(source, graph.Row) : null;
            if (type is null)
                return;
            Walk(client, graph, new NeoTypeSourcePosition(rowId, placement, type, type, null, declared.type, null), graph.Apply);
        }

        /// <summary>
        /// Places a P75 replay's virtual <paramref name="rows"/> under their
        /// instance <paramref name="root"/>'s stored position. The replay
        /// built them under an ownerless temporary root, whose stamp the
        /// instance root needn't store. Rows the store holds keep their own.
        /// A sparse stored class row omits the fields the replay rebuilt:
        /// <paramref name="links"/> holds them, by field, per stored row. A
        /// stored row can also drop a replayed row, such as a stored list
        /// that removed a default entry, which a later write may restore:
        /// <paramref name="parents"/>, built only when one is, places it
        /// under its replayed parent.
        /// <paramref name="footprint"/> holds every id the expansion indexed,
        /// and the walk stays inside it. A replayed row is owned by the root,
        /// by another replayed row or by a stored row the expansion overlaid,
        /// so no row outside the footprint leads to one. A nested root left
        /// outside it places its own rows when it replays.
        /// Rows that already <see cref="SitsAsReplayed">sit as the replay
        /// placed them</see> are left as they are.
        /// </summary>
        internal static void PlaceVirtual(
            NeoClient client,
            MemberValue root,
            Member member,
            IReadOnlyDictionary<string, MemberValue> rows,
            IReadOnlyDictionary<string, Dictionary<string, string>> links,
            Func<IReadOnlyDictionary<string, (string ParentId, Member ParentMember)>> parents,
            NeoValueOwnership ownership,
            HashSet<string> footprint)
        {
            Func<string, MemberValueBase?> lookup = id =>
                id == root.id ? root
                : rows.TryGetValue(id, out MemberValue? row) ? row
                : client.TryGetValue(id, out MemberValue? stored) ? stored
                : null;
            NeoTypeSourcePosition? position = PlacedRowPosition(client, root.id, root, member, lookup);
            bool asReplayed = position is not null && SitsAsReplayed(client, root, position, rows, footprint);
            if (asReplayed && !NeoClient.VerifiesReplayShortcuts)
                return;
            // Every replayed row is in the footprint.
            Func<string, bool> within = id => id == root.id || footprint.Contains(id);
            Dictionary<string, List<string>>? unordered = null;
            foreach (MemberValue row in rows.Values)
            {
                if (row.containerId is not string containerId)
                    continue;
                unordered ??= new Dictionary<string, List<string>>(StringComparer.Ordinal);
                if (!unordered.TryGetValue(containerId, out List<string>? entries))
                    unordered[containerId] = entries = new List<string>();
                entries.Add(row.id);
            }
            var graph = new RowsGraph(
                id => rows.TryGetValue(id, out MemberValue? row) ? row : Linked(lookup(id), id),
                id => unordered is not null && unordered.TryGetValue(id, out List<string>? entries)
                    ? entries
                    : client.EnumerateContainerMemberValueIds(ownership, id));
            var placed = new HashSet<string>(StringComparer.Ordinal);
            Action<NeoTypeSourceRequirement> visit = requirement =>
            {
                // Only a replayed row is ever asked whether the walk placed it.
                if (!rows.ContainsKey(requirement.RowId))
                    return;
                placed.Add(requirement.RowId);
                if (requirement.RowId == root.id)
                    return;
                if (asReplayed && Changes(requirement))
                    throw new InvalidOperationException($"Replayed value \"{requirement.RowId}\" sits differently under its root \"{root.id}\" than the replay placed it.");
                Apply(requirement);
            };
            Walk(client, graph, position, visit, within);
            IReadOnlyDictionary<string, (string ParentId, Member ParentMember)>? replayParents = null;
            foreach (string rowId in rows.Keys)
                PlaceDropped(rowId);

            // A replayed row no stored row reaches sits where the replay put it.
            void PlaceDropped(string rowId)
            {
                if (placed.Contains(rowId) || !(replayParents ??= parents()).TryGetValue(rowId, out var parent))
                    return;
                if (rows.ContainsKey(parent.ParentId))
                    PlaceDropped(parent.ParentId);
                if (placed.Contains(rowId) || graph.Row(parent.ParentId) is not MemberValueBase parentRow)
                    return;
                Walk(client, graph, ChildPosition(client, rowId, parent.ParentId, parentRow, parent.ParentMember, graph.Row), visit, within);
            }

            // The walk reads a stored row with its replayed fields linked in;
            // the fields it stores win.
            MemberValueBase? Linked(MemberValueBase? row, string id)
            {
                if (row is not ObjectMemberValue stored || !links.TryGetValue(id, out Dictionary<string, string>? fields))
                    return row;
                var linkedFields = new Dictionary<string, string>(fields, StringComparer.Ordinal);
                if (stored.value is not null)
                    foreach (var pair in stored.value)
                        linkedFields[pair.Key] = pair.Value;
                return stored.ReadOnlyViewOver(linkedFields);
            }
        }

        private static string? RootMemberId(string parentId, string prefix) =>
            parentId.StartsWith(prefix, StringComparison.Ordinal) ? parentId.Substring(prefix.Length) : null;

        /// <summary>Places a member root a write created, such as a parentless node's: its declarations close its type.</summary>
        internal static void PlaceCreatedRoot(NeoClient client, NeoWritePlan plan, string rootId, Member member) =>
            PlaceCreatedRoot(client, plan, rootId, member, client.SchemaOwnerClassId(member.id));

        private static void PlaceCreatedRoot(NeoClient client, NeoWritePlan plan, string rootId, Member member, string? declaringClassId)
        {
            if (plan.Resolve(rootId) is not (ObjectMemberValue or ArrayMemberValue))
                return;
            var graph = new PlanGraph(client, plan);
            Walk(client, graph, RootPosition(client, rootId, SchemaMember(client, member), declaringClassId), graph.Apply);
        }

        /// <summary>A generic static is placed by its closed owner, without an instance row.</summary>
        internal static void PlaceStaticConstructionRoot(NeoClient client, NeoWritePlan plan, string rootId, Member member, TypeBinding construction)
        {
            if (plan.Resolve(rootId) is not (ObjectMemberValue or ArrayMemberValue))
                return;
            var graph = new PlanGraph(client, plan);
            Member placement = SchemaMember(client, member);
            TypeBinding type = SourcedMemberType(client, placement, construction.Bindings!);
            var position = new NeoTypeSourcePosition(rootId, placement, type, type, null, DeclaredMemberType(client, placement), null);
            Walk(client, graph, position, graph.Apply);
        }

        /// <summary>
        /// Places a construction's rows before it publishes: a fresh
        /// construction is ownerless, so its root is a binding node and every
        /// row under it takes the type its stamp gives it. A row the
        /// construction imported is already in Session, so one whose
        /// placement changes gets a placed copy, returned for the caller to
        /// commit once the construction publishes: its typeSource may name
        /// a staged row.
        /// </summary>
        /// <param name="staged">The rows by id, when preparing the graph already indexed them.</param>
        /// <param name="localReplay">Whether a replay built every row here, so the rows may already sit as placed.</param>
        internal static List<MemberValue>? PlaceConstructed(
            NeoClient client, ObjectMemberValue root, IReadOnlyList<MemberValue> rows,
            Dictionary<string, MemberValue>? staged = null, bool localConstruction = false)
        {
            bool alreadyPlaced = localConstruction && staged is not null && NeedsNoConstructionPlacement(client, root, rows, staged);
            if (alreadyPlaced && !NeoClient.VerifiesReplayShortcuts)
                return null;
            // Binding delegates added imported rows. An import must be read
            // after commit and copied on change, never treated as staged.
            if (staged is not null && staged.Count != rows.Count)
            {
                staged.Clear();
                for (int i = 0; i < rows.Count; i++)
                    staged.Add(rows[i].id, rows[i]);
            }
            return PlaceConstructedRows(client, rows, new[] { OwnerlessPosition(root.id) }, staged, alreadyPlaced);
        }

        // Check the fresh rows. Imported subtrees were already placed
        // before attachment. No class parameter can type a container if
        // every class is non-generic. A stamped generic root is also fine
        // when all its children are untyped leaves.
        private static bool NeedsNoConstructionPlacement(
            NeoClient client, ObjectMemberValue root, IReadOnlyList<MemberValue> rows,
            Dictionary<string, MemberValue> staged)
        {
            NeoClassNode owner = client.ResolveClassNode(root.classId!);
            if ((owner.OwnParamIds.Length == 0) != (root.genericBindings is null)
                || staged.Count != rows.Count && owner.DeclaresParam)
                return false;
            for (int i = 0; i < rows.Count; i++)
            {
                MemberValue row = rows[i];
                if (row.typeSource is not null || row.valueType is not null || row.constructorArgs is not null)
                    return false;
                if (!ReferenceEquals(root, row))
                {
                    if (row.genericBindings is not null)
                        return false;
                    if (IsUntyped(row))
                        continue;
                    if (owner.DeclaresParam)
                        return false;
                    if (row is ObjectMemberValue && (row.classId is not string id || client.ResolveClassNode(id).DeclaresParam))
                        return false;
                }
                if (row is ObjectMemberValue { value: { } fields })
                {
                    foreach (var field in fields)
                        if (field.Value is not null && !staged.ContainsKey(field.Value))
                            return false;
                }
                if (row is ArrayMemberValue { value: { } entries })
                {
                    foreach (string child in entries)
                        if (child is not null && !staged.ContainsKey(child))
                            return false;
                }
            }
            return true;
        }

        internal static List<MemberValue>? PlaceConstructedArgument(
            NeoClient client, string rootId, Member member, IReadOnlyList<MemberValue> rows) =>
            PlaceConstructedRows(client, rows, new[] { RootPosition(client, rootId, member)! });

        /// <summary>Places only newly recorded arguments; fields were placed when the graph was prepared.</summary>
        internal static List<MemberValue>? PlaceConstructorArguments(NeoClient client, ObjectMemberValue root)
        {
            if (root.instanceConstructorId is not string constructorId
                || root.constructorArgs is not { Count: > 0 }
                || !client.TryGetConstructor(constructorId, out ConstructorRecord? constructor))
                return null;
            // Only a recorded row can need placement. During replay, an
            // argument borrowed from an immutable class or one of the root's
            // own fields already has the placement ArgumentRow would keep.
            bool replay = client.IsReplayingVirtualInstance;
            bool needsPlacement = false;
            bool scannedFields = false;
            HashSet<string>? fieldIds = null;
            for (int i = 0; i < constructor.argumentTypes.Length; i++)
            {
                FunctionArgumentTypeInfo parameter = constructor.argumentTypes[i];
                if (parameter.type != MemberKind.Generic && !ConstructorArgumentStoresRow(parameter))
                    continue;
                if (replay)
                {
                    root.constructorArgs.TryGetValue(NeoClient.ConstructorParameterId(constructor, i), out JToken? token);
                    if (NeoClient.ConstructorArgumentRowId(token) is not string id
                        || client.IsAuthoredClassOwnedBy(id, NeoValueOwnership.Asset))
                        continue;
                    if (client.InfersCommittedParents && root.value is { } fields)
                    {
                        // One argument scans the fields. A second indexes
                        // them, so a wide constructor stays linear.
                        if (scannedFields)
                            fieldIds ??= new HashSet<string>(fields.Values, StringComparer.Ordinal);
                        scannedFields = true;
                        if (fieldIds?.Contains(id) ?? fields.ContainsValue(id))
                            continue;
                    }
                }
                needsPlacement = true;
                break;
            }
            // Tests place a replay's arguments anyway, and no row may change.
            if (!needsPlacement && !(replay && NeoClient.VerifiesReplayShortcuts))
                return null;

            MemberValueBase? Lookup(string id) => client.TryGetValue(NeoValueOwnership.Session, id, out MemberValue? row) ? row : null;
            MemberValueBase? ArgumentRow(string id)
            {
                // A borrowed row keeps its existing placement. Check for a
                // field or entry first: reading the target can replay its parents.
                if (client.IsAuthoredClassOwnedBy(id, NeoValueOwnership.Asset) || client.HasFieldOrEntryPlacementParent(id))
                    return null;
                var row = Lookup(id);
                return row is MemberValue { containerId: not null } ? null : row;
            }
            var positions = new List<NeoTypeSourcePosition>();
            NeoTypeSourcePosition position = root.typeSource is null
                ? OwnerlessPosition(root.id)
                : PlacedRowPosition(client, root.id, root,
                    NeoTypeBindingViews.View(TypeSourceType(root.id, root.typeSource,
                        root.typeSource.ValueId is string originId ? Lookup(originId) : null)), Lookup)!;
            PlaceClassRow(client, root, constructor.classId, position, root.typeSource is null,
                null, (argument, _) => positions.Add(argument), Lookup, constructorArguments: true, fields: false, argumentRows: ArgumentRow);
            return positions.Count == 0
                ? null
                : PlaceConstructedRows(client, Array.Empty<MemberValue>(), positions, alreadyPlaced: !needsPlacement);
        }

        private static List<MemberValue>? PlaceConstructedRows(
            NeoClient client, IReadOnlyList<MemberValue> rows, IEnumerable<NeoTypeSourcePosition> positions,
            Dictionary<string, MemberValue>? index = null, bool alreadyPlaced = false)
        {
            var staged = index ?? new Dictionary<string, MemberValue>(rows.Count, StringComparer.Ordinal);
            Dictionary<string, List<string>>? unordered = null;
            for (int i = 0; i < rows.Count; i++)
            {
                MemberValue row = rows[i];
                if (index is null)
                    staged[row.id] = row;
                if (row.containerId is not string containerId)
                    continue;
                unordered ??= new Dictionary<string, List<string>>(StringComparer.Ordinal);
                if (!unordered.TryGetValue(containerId, out List<string>? entries))
                    unordered[containerId] = entries = new List<string>();
                entries.Add(row.id);
            }
            Dictionary<string, MemberValue>? imports = null;
            MemberValue? Lookup(string id)
            {
                if (!staged.TryGetValue(id, out MemberValue? row)
                    && (imports is null || !imports.TryGetValue(id, out row))
                    && !client.TryGetValue(NeoValueOwnership.Session, id, out row))
                    return null;
                // Place never descends into an untyped leaf. A clean leaf
                // needs neither a visit nor a place on the pending stack.
                return !NeoClient.VerifiesReplayShortcuts && IsCleanReplayedLeaf(row) ? null : row;
            }
            bool IsCleanReplayedLeaf(MemberValue row) =>
                client.IsReplayingVirtualInstance && row.typeSource is null
                && row.genericBindings is null && row.valueType is null && IsUntyped(row);
            var graph = new RowsGraph(
                Lookup,
                id => unordered is not null && unordered.TryGetValue(id, out List<string>? entries)
                    ? entries
                    : client.EnumerateContainerMemberValueIds(NeoValueOwnership.Session, id));
            Walk(client, graph, positions, placed =>
            {
                // Tests visit what a game skips, and none of it may change.
                if ((alreadyPlaced || (placed.Row is MemberValue leaf && IsCleanReplayedLeaf(leaf))) && Changes(placed))
                    throw new InvalidOperationException($"Constructed row '{placed.RowId}' still needs placement.");
                if (staged.ContainsKey(placed.RowId) || !Changes(placed))
                {
                    Apply(placed);
                    return;
                }
                MemberValue copy = client.CloneRowForWrite((MemberValue)placed.Row);
                Apply(placed.Of(copy));
                (imports ??= new Dictionary<string, MemberValue>(StringComparer.Ordinal))[copy.id] = copy;
            });
            return imports is null ? null : new List<MemberValue>(imports.Values);
        }

        private static void VerifyUnchangedPlacement(NeoTypeSourceRequirement placed)
        {
            if (Changes(placed))
                throw new InvalidOperationException($"Moving '{placed.RowId}' changed its type source.");
        }

        /// <summary>Whether applying <paramref name="placed"/> would change its row.</summary>
        private static bool Changes(NeoTypeSourceRequirement placed)
        {
            MemberValueBase row = placed.Row;
            if (placed.BindingClassId is not null && row.classId != placed.BindingClassId)
                return true;
            Dictionary<string, TypeBinding>? stamp = (row as MemberValue)?.genericBindings;
            if (placed.StampParams is null || placed.StampParams.Length == 0 ? stamp is not null : stamp is null)
                return true;
            return !Equals(row.typeSource, placed.TypeSource);
        }

        /// <summary>The rows a walk reads from a list of them and the store.</summary>
        private sealed class RowsGraph : INeoTypeSourceGraph
        {
            private readonly Func<string, MemberValueBase?> row;
            private readonly Func<string, IEnumerable<string>> unorderedEntryIds;

            internal RowsGraph(Func<string, MemberValueBase?> row, Func<string, IEnumerable<string>> unorderedEntryIds)
            {
                this.row = row;
                this.unorderedEntryIds = unorderedEntryIds;
            }

            public MemberValueBase? Row(string valueId) => row(valueId);

            public IEnumerable<string> UnorderedEntryIds(string containerId) => unorderedEntryIds(containerId);
        }

        /// <summary>The rows a write plan reads, staging each committed row its placement changes.</summary>
        private sealed class PlanGraph : INeoTypeSourceGraph
        {
            private readonly NeoClient client;
            private readonly NeoWritePlan plan;

            internal PlanGraph(NeoClient client, NeoWritePlan plan)
            {
                this.client = client;
                this.plan = plan;
            }

            public MemberValueBase? Row(string valueId) =>
                plan.HeldBy?.PendingRow(valueId) ?? plan.Resolve(valueId);

            public IEnumerable<string> UnorderedEntryIds(string containerId)
            {
                foreach (string id in plan.ContainerCandidates(containerId))
                    yield return id;
                if (!plan.TryGetOwnership(containerId, out NeoValueOwnership ownership) || ownership == NeoValueOwnership.Asset)
                    yield break;
                foreach (string id in client.EnumerateContainerMemberValueIds(ownership, containerId))
                    if (!plan.WritesRow(id))
                        yield return id;
            }

            internal void Apply(NeoTypeSourceRequirement placed)
            {
                if (!Changes(placed))
                    return;
                var row = (MemberValue)placed.Row;
                if (!plan.TryGetOwnership(row.id, out NeoValueOwnership ownership))
                    throw new InvalidOperationException($"Placed row \"{row.id}\" has no store.");
                // A held batch stages a pending collection's own copy of the row
                // last, after it may have published the plan's. Place both.
                if (plan.HeldBy?.Collection(ownership, row.id) is { } pending)
                {
                    NeoTypeSources.Apply(placed.Of(pending.Row));
                    row = plan.Resolve(ownership, row.id)!;
                }
                if (!plan.Rows.TryGetValue((ownership, row.id), out MemberValue? staged) || !ReferenceEquals(staged, row))
                {
                    row = client.CloneRowForWrite(row);
                    plan.Set(ownership, row, silent: true);
                    if (plan.HeldBy is { HasAttachments: true } batch)
                        batch.MoveAttachments(new[] { row.id }, ownership, ownership);
                }
                NeoTypeSources.Apply(placed.Of(row));
            }
        }

        // ------------------------------------------------------------------
        // Sourced types (type-sources.ts).
        // ------------------------------------------------------------------

        /// <summary>
        /// Only binding nodes store a stamp: a class row in an <c>object</c>,
        /// interface or type-parameter slot, in a slot that admits a narrower
        /// construction, or with no slot.
        /// </summary>
        private static bool IsBindingNodePlacement(NeoClient client, Member? placement)
        {
            switch (placement)
            {
                case null:
                case ObjectMember:
                case GenericMember:
                    return true;
                case ClassMember classMember:
                    return classMember.DeclaredInterfaceId is not null || NeoGenericResolution.AdmitsNarrowedConstruction(client, classMember);
                default:
                    return false;
            }
        }

        /// <summary>The source's binding at <paramref name="path"/>, as a sourced type.</summary>
        private static TypeBinding SourcePathType(IReadOnlyList<string> path) =>
            TypeBinding.Open(SourceOwner, PathJson(path));

        private static bool IsSourceOwned(TypeBinding type) =>
            type.Kind == TypeBindingKind.Open
            && type.Definition!.Type == MemberKind.Class
            && type.Definition.ClassId == SourceOwnerClassId;

        private static string[]? SourcePathOf(TypeBinding type)
        {
            if (!IsSourceOwned(type) || type.Param == DependentParam)
                return null;
            return PlainPath(type.Param!)
                ?? JsonConvert.DeserializeObject<string[]>(type.Param!)
                ?? throw new InvalidOperationException($"Sourced path '{type.Param}' is not a key list.");
        }

        /// <summary>
        /// The environment a class row reads its members in: each own param
        /// from <paramref name="ownArgument"/>, each base param from the
        /// chain's <c>extendsGenericBindings</c>. A param left out stays out.
        /// </summary>
        private static Dictionary<string, TypeBinding> ClassSourcedEnv(
            NeoClient client,
            string classId,
            Func<string, TypeBinding?> ownArgument)
        {
            IList<NeoSchemaClass> chain = client.ResolveClassInheritanceChain(classId);
            var env = new Dictionary<string, TypeBinding>(StringComparer.Ordinal);
            if (chain.Count == 0)
                return env;
            if (chain[0].genericParams is { } own)
                foreach (GenericParamDeclaration param in own)
                    if (ownArgument(param.id) is TypeBinding argument)
                        env[param.id] = argument;
            for (int level = 1; level < chain.Count; level++)
            {
                NeoSchemaClass child = chain[level - 1];
                if (chain[level].genericParams is not { } inherited)
                    continue;
                foreach (GenericParamDeclaration param in inherited)
                {
                    if (child.extendsGenericBindings is null
                        || !child.extendsGenericBindings.TryGetValue(param.id, out TypeBinding? binding))
                    {
                        continue;
                    }
                    env[param.id] = Substitute(binding, open => env.TryGetValue(open.Param!, out TypeBinding? bound) ? bound : null);
                }
            }
            return env;
        }

        /// <summary>A class row's environment in a slot typed <paramref name="position"/>, read against the source.</summary>
        private static Dictionary<string, TypeBinding> RowSourcedEnv(
            NeoClient client,
            string classId,
            TypeBinding position,
            string? positionClassId,
            Func<string, TypeBinding?> realArgument,
            string? templateClassId)
        {
            if (!NamesSource(position, templateClassId))
                return ClassSourcedEnv(client, classId, realArgument);
            bool sameClass = positionClassId == classId;
            string[]? path = SourcePathOf(position);
            if (sameClass && path is not null)
                return ClassSourcedEnv(client, classId, paramId => SourcePathType(ExtendPath(path, paramId)));
            if (sameClass && position.Kind == TypeBindingKind.Closed && position.Head!.Type == MemberKind.Class)
            {
                IReadOnlyDictionary<string, TypeBinding>? bindings = position.Bindings;
                return ClassSourcedEnv(client, classId, paramId =>
                    bindings is not null && bindings.TryGetValue(paramId, out TypeBinding? bound) && bound.Kind != TypeBindingKind.Definition
                        ? bound
                        : null);
            }
            return ClassSourcedEnv(client, classId, _ => SourceDependent);
        }

        /// <summary>The type <paramref name="member"/> declares, read against the source.</summary>
        private static TypeBinding SourcedMemberType(NeoClient client, Member member, IReadOnlyDictionary<string, TypeBinding> env)
        {
            DeclaredType declared = Declared(client, member);
            // A declared type that names no param reads the same in every env.
            return declared.namesParam ? InEnv(member, declared, env) : declared.type;
        }

        /// <summary>A declared type that names a param, read in <paramref name="env"/>: its open arms mark each param it names.</summary>
        private static TypeBinding InEnv(Member member, DeclaredType declared, IReadOnlyDictionary<string, TypeBinding> env) =>
            Substitute(declared.type, (member, env), static (read, open) =>
                read.env.TryGetValue(open.Param!, out TypeBinding? bound)
                    ? bound
                    : throw new InvalidOperationException($"Member '{read.member.id}' names param '{open.Param}', which its placement leaves unbound."));

        /// <summary>
        /// The type <paramref name="member"/> declares, each param it names
        /// open under the <c>$declared</c> owner: whether a row needs
        /// typeSource, and what a container reader matches its type against.
        /// Depends only on the schema, so it's memoized per member until the
        /// client's schema resolutions reset.
        /// </summary>
        private static TypeBinding DeclaredMemberType(NeoClient client, Member member) =>
            Declared(client, member).type;

        private static DeclaredType Declared(NeoClient client, Member member)
        {
            object resolution = client.SchemaResolution;
            if (Volatile.Read(ref member.declaredType) is { } memoized && ReferenceEquals(memoized.resolution, resolution))
                return memoized;
            bool namesParam = false;
            TypeBinding type = ArgumentOfMember(client, member, paramId =>
            {
                namesParam = true;
                return TypeBinding.Open(DeclaredOwner, paramId);
            });
            var declared = new DeclaredType(resolution, type, namesParam);
            Volatile.Write(ref member.declaredType, declared);
            return declared;
        }

        /// <summary>A member's <see cref="DeclaredMemberType"/> under one schema resolution.</summary>
        internal sealed class DeclaredType
        {
            internal readonly object resolution;
            internal readonly TypeBinding type;
            // Whether the type names a param, so reading it in an env can change it.
            internal readonly bool namesParam;

            internal DeclaredType(object resolution, TypeBinding type, bool namesParam)
            {
                this.resolution = resolution;
                this.type = type;
                this.namesParam = namesParam;
            }
        }

        /// <summary>The type at <paramref name="key"/> of a container typed <paramref name="container"/>.</summary>
        private static TypeBinding SourcedEntryType(TypeBinding container, string key)
        {
            if (IsSourceOwned(container))
            {
                string[]? path = SourcePathOf(container);
                return path is null ? SourceDependent : SourcePathType(ExtendPath(path, key));
            }
            if (container.Kind != TypeBindingKind.Closed)
                throw new InvalidOperationException($"A container typed by param '{container.Param}' has no entry type.");
            if (container.Bindings is null || !container.Bindings.TryGetValue(key, out TypeBinding? entry))
                throw new InvalidOperationException($"A {container.Head!.Type} container binds no position '{key}'.");
            if (entry.Kind == TypeBindingKind.Definition)
                throw new InvalidOperationException($"A {container.Head!.Type} container holds a generic definition at '{key}'.");
            return entry;
        }

        /// <summary>
        /// The typeSource a row that needs one stores (§12.1): the
        /// binding-key path when its type is a binding the source holds, and
        /// otherwise its own type over the source's params, naming the source
        /// exactly when it stays open. A template row's type stays open over
        /// its owning class's params, with no row.
        /// </summary>
        private static NeoTypeSource TypeSourceOf(
            NeoTypeSourceOrigin? origin,
            TypeBinding type,
            TypeBinding concrete,
            string? templateClassId)
        {
            string[]? exact = SourcePathOf(type);
            if (exact is { Length: > 0 })
            {
                if (origin is null)
                    throw new InvalidOperationException("A row's type is a source binding, but no binding node or box row owns it.");
                return NeoTypeSource.AtPath(origin.ValueId, exact);
            }
            TypeBinding own = origin is null || !NamesSource(type, templateClassId)
                ? ClosedType(type, concrete, templateClassId)
                : OverSourceParams(type, origin, concrete);
            return origin is not null && HasOpenArm(own)
                ? NeoTypeSource.OfType(own, origin.ValueId)
                : NeoTypeSource.OfType(own);
        }

        private static TypeBinding ClosedType(TypeBinding type, TypeBinding concrete, string? templateClassId)
        {
            if (NamesSource(type, templateClassId))
                throw new InvalidOperationException("A row's type names a source binding, but no binding node or box row owns it.");
            if (templateClassId is null && !IsFullyClosed(concrete))
                throw new InvalidOperationException("A row whose declarations close its type has an open type.");
            return concrete;
        }

        /// <summary>Whether a position's type reads anything from its source.</summary>
        private static bool NamesSourceBinding(TypeBinding type, string? templateClassId) =>
            SourcePathOf(type) is not null || NamesSource(type, templateClassId);

        /// <summary>
        /// A sourced type over the source's own params: each one-key source
        /// path is <c>Open(sourceClass, param)</c>. A type naming any other
        /// source position stores its closed type, which needs no hop.
        /// </summary>
        private static TypeBinding OverSourceParams(TypeBinding type, NeoTypeSourceOrigin origin, TypeBinding concrete)
        {
            bool foreign = false;
            TypeBinding mapped = Substitute(type, open =>
            {
                if (!IsSourceOwned(open))
                    return null;
                string[]? path = SourcePathOf(open);
                if (origin.ClassId is null || path is null || path.Length != 1)
                {
                    foreign = true;
                    return null;
                }
                return TypeBinding.Open(new TypeDefinition(MemberKind.Class, classId: origin.ClassId), path[0]);
            });
            if (!foreign)
                return mapped;
            if (!IsFullyClosed(concrete))
                throw new InvalidOperationException($"A container behind a class slot names source \"{origin.ValueId}\" at no param, and its closed type is unknown.");
            return concrete;
        }

        private static bool NamesSource(TypeBinding type, string? templateClassId)
        {
            if (type.Kind == TypeBindingKind.Open)
            {
                if (IsSourceOwned(type))
                    return true;
                if (templateClassId is not null && type.Definition!.ClassId == templateClassId)
                    return false;
                throw new InvalidOperationException($"A placed row's type names param '{type.Param}', which no owner binds.");
            }
            if (type.BindingMap is null)
                return false;
            foreach (KeyValuePair<string, TypeBinding> pair in type.BindingMap)
                if (pair.Value.Kind != TypeBindingKind.Definition && NamesSource(pair.Value, templateClassId))
                    return true;
            return false;
        }

        // ------------------------------------------------------------------
        // Member types (type-binding-views.ts typeArgumentOfMember).
        // ------------------------------------------------------------------

        /// <summary>
        /// Whether a type spells <paramref name="member"/>. A function
        /// reference, a callable, a Lookup bound to a collection or a Lookup
        /// of a Lookup selection has none, nor does a container of one.
        /// </summary>
        private static bool HasTypeBinding(NeoClient client, Member member)
        {
            switch (member.kind)
            {
                case MemberKind.Null:
                case MemberKind.FunctionRef:
                case MemberKind.NSFunction:
                case MemberKind.Function:
                case MemberKind.NSProperty:
                case MemberKind.Variant:
                    return false;
            }
            switch (member)
            {
                // No type binding spells a Lookup of a Lookup selection.
                case LookupMember lookup:
                    return lookup.collectionMemberId is null && lookup.declaredTypeInfo is not LookupTypeInfo;
                case ListMember list:
                    return Inner(client, list.entryMemberId);
                case DictionaryMember dictionary:
                    return (dictionary.keyMemberId is not string keyId || Inner(client, keyId))
                        && Inner(client, dictionary.entryMemberId);
                case TupleMember tuple:
                    foreach (string elementMemberId in tuple.elementMemberIds)
                    {
                        if (!Inner(client, elementMemberId))
                            return false;
                    }
                    return true;
                default:
                    return true;
            }

            static bool Inner(NeoClient client, string id) =>
                client.TryGetMember(id, out Member? found) && HasTypeBinding(client, found);
        }

        /// <summary>
        /// The type argument <paramref name="member"/> declares, each param it
        /// names read through <paramref name="param"/>.
        /// </summary>
        internal static TypeBinding ArgumentOfMember(NeoClient client, Member member, Func<string, TypeBinding> param)
        {
            bool required = member.Requirement == NeoMemberRequirementKind.Required;
            TypeBinding Of(string id, string label)
            {
                if (!client.TryGetMember(id, out Member? inner))
                    throw new InvalidOperationException($"Member '{member.id}' names missing {label} '{id}'.");
                return ArgumentOfMember(client, inner, param);
            }
            TypeBinding FromTypeInfo(TypeInfo typeInfo) =>
                Substitute(NeoTypeBindings.ArgumentOf(NeoTypeRules.Declared(typeInfo)), open => param(open.Param!));
            TypeBinding SetOf(TypeBinding element) => Positional(new TypeHead(MemberKind.Set, required), element);
            switch (member)
            {
                case GenericMember generic:
                    return param(generic.genericParamId);
                case ClassMember classMember:
                    {
                        TypeHead head = classMember.DeclaredInterfaceId is string interfaceId
                            ? new TypeHead(MemberKind.Interface, required, interfaceId: interfaceId)
                            : new TypeHead(MemberKind.Class, required, classId: classMember.DeclaredClassId);
                        Dictionary<string, TypeBinding>? arguments = null;
                        if (classMember.TypeArguments is { } declared)
                        {
                            arguments = new Dictionary<string, TypeBinding>(declared.Count, StringComparer.Ordinal);
                            foreach (KeyValuePair<string, TypeBinding> pair in declared)
                                arguments[pair.Key] = pair.Value.Kind == TypeBindingKind.Definition
                                    ? pair.Value
                                    : Substitute(pair.Value, open => param(open.Param!));
                        }
                        return TypeBinding.Closed(head, arguments);
                    }
                case EnumMember enumMember:
                    {
                        bool multi = enumMember.Selection == NeoMemberSelectionKind.Multi;
                        TypeBinding option = TypeBinding.Closed(new TypeHead(MemberKind.Enum, multi || required, enumId: enumMember.enumId));
                        return multi ? SetOf(option) : option;
                    }
                case DialogueLookupMember dialogue:
                    return dialogue.Selection == NeoMemberSelectionKind.Multi
                        ? SetOf(TypeBinding.Closed(new TypeHead(MemberKind.DialogueLookup, true)))
                        : TypeBinding.Closed(new TypeHead(MemberKind.DialogueLookup, required));
                case LookupMember lookup:
                    {
                        if (lookup.collectionMemberId is not null)
                            throw new InvalidOperationException($"Member '{member.id}' is a Lookup bound to a collection, which no type represents.");
                        TypeBinding target = FromTypeInfo(lookup.declaredTypeInfo
                            ?? throw new InvalidOperationException($"Member '{member.id}' is a Lookup with no declared type."));
                        return lookup.Selection == NeoMemberSelectionKind.Multi
                            ? SetOf(Positional(new TypeHead(MemberKind.Reference, true), target))
                            : Positional(new TypeHead(MemberKind.Reference, required), target);
                    }
                case SetMember set:
                    return SetOf(Of(set.entryMemberId, "entry member"));
                case ListMember list:
                    return Positional(new TypeHead(MemberKind.List, required), Of(list.entryMemberId, "entry member"));
                case DictionaryMember dictionary:
                    {
                        TypeBinding key = dictionary.keyMemberId is string keyId
                            ? Of(keyId, "key member")
                            : dictionary.keyEnumId is string keyEnumId
                            ? TypeBinding.Closed(new TypeHead(MemberKind.Enum, true, enumId: keyEnumId))
                            : TypeBinding.Closed(new TypeHead(MemberKind.String, true));
                        return Positional(new TypeHead(MemberKind.Dictionary, required), key, Of(dictionary.entryMemberId, "entry member"));
                    }
                case TupleMember tuple:
                    return Positional(
                        new TypeHead(MemberKind.Tuple, required),
                        Array.ConvertAll(tuple.elementMemberIds, id => Of(id, "tuple element")));
                case DelegateMember delegateMember:
                    return FromTypeInfo(new DelegateTypeInfo
                    {
                        type = MemberKind.NSDelegate,
                        required = required,
                        returnTypeInfo = delegateMember.returnTypeInfo,
                        argumentTypes = delegateMember.argumentTypes,
                    });
                case ActionMember actionMember:
                    return FromTypeInfo(new ActionTypeInfo
                    {
                        type = MemberKind.NSAction,
                        required = required,
                        argumentTypes = actionMember.argumentTypes,
                    });
                case ObjectMember objectMember:
                    return TypeBinding.Closed(new TypeHead(MemberKind.Object, required, objectType: objectMember.objectType));
            }
            switch (member.kind)
            {
                case MemberKind.Bool:
                case MemberKind.Int:
                case MemberKind.Float:
                case MemberKind.String:
                case MemberKind.Decimal:
                case MemberKind.Sprite:
                case MemberKind.Audio:
                case MemberKind.Vector2:
                case MemberKind.Vector2Int:
                case MemberKind.Vector3:
                case MemberKind.Vector3Int:
                case MemberKind.Color:
                    return TypeBinding.Closed(new TypeHead(member.kind, required));
                default:
                    throw new InvalidOperationException($"Member '{member.id}' of kind {member.kind} has no type binding.");
            }
        }

        private static TypeBinding Positional(TypeHead head, params TypeBinding[] positions)
        {
            if (positions.Length == 0)
                return TypeBinding.Closed(head);
            var bindings = new Dictionary<string, TypeBinding>(positions.Length, StringComparer.Ordinal);
            for (int index = 0; index < positions.Length; index++)
                bindings[index.ToString(System.Globalization.CultureInfo.InvariantCulture)] = positions[index];
            return TypeBinding.Closed(head, bindings);
        }

        // ------------------------------------------------------------------
        // Binding helpers.
        // ------------------------------------------------------------------

        /// <summary><paramref name="binding"/> with each open arm <paramref name="resolve"/> answers replaced.</summary>
        internal static TypeBinding Substitute(TypeBinding binding, Func<TypeBinding, TypeBinding?> resolve) =>
            Substitute(binding, resolve, static (resolve, open) => resolve(open));

        /// <summary>
        /// <see cref="Substitute(TypeBinding, Func{TypeBinding, TypeBinding?})"/>
        /// with what the resolver reads passed as <paramref name="state"/>, so
        /// a caller on a per-row path allocates no closure.
        /// </summary>
        private static TypeBinding Substitute<TState>(TypeBinding binding, TState state, Func<TState, TypeBinding, TypeBinding?> resolve)
        {
            if (binding.Kind == TypeBindingKind.Open)
                return resolve(state, binding) ?? binding;
            if (binding.Kind != TypeBindingKind.Closed || binding.BindingMap is null)
                return binding;
            Dictionary<string, TypeBinding>? bindings = null;
            foreach (KeyValuePair<string, TypeBinding> pair in binding.BindingMap)
            {
                if (pair.Value.Kind == TypeBindingKind.Definition)
                    continue;
                TypeBinding next = Substitute(pair.Value, state, resolve);
                if (ReferenceEquals(next, pair.Value))
                    continue;
                bindings ??= new Dictionary<string, TypeBinding>(binding.BindingMap, StringComparer.Ordinal);
                bindings[pair.Key] = next;
            }
            return bindings is null ? binding : TypeBinding.Closed(binding.Head!, bindings);
        }

        /// <summary>Whether <paramref name="binding"/> names no type parameter at any depth.</summary>
        internal static bool IsFullyClosed(TypeBinding binding)
        {
            if (binding.Kind != TypeBindingKind.Closed)
                return false;
            if (binding.BindingMap is not null)
                foreach (KeyValuePair<string, TypeBinding> pair in binding.BindingMap)
                    if (pair.Value.Kind != TypeBindingKind.Definition && !IsFullyClosed(pair.Value))
                        return false;
            return true;
        }

        /// <summary>Whether <paramref name="binding"/> has an open arm at any depth.</summary>
        internal static bool HasOpenArm(TypeBinding binding)
        {
            if (binding.Kind == TypeBindingKind.Open)
                return true;
            if (binding.BindingMap is not null)
                foreach (KeyValuePair<string, TypeBinding> pair in binding.BindingMap)
                    if (HasOpenArm(pair.Value))
                        return true;
            return false;
        }
    }
}
