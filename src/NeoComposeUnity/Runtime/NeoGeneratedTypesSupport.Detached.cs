// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Member = NeoCompose.Runtime.Json.Member;

namespace NeoCompose.Runtime
{
    public static partial class NeoGeneratedTypesSupport
    {
        internal enum DetachedSlotKind : byte
        {
            Leaf,
            Class,
            List,
            HashCollection,
        }

        internal static readonly object UnreadDefault = new();

        /// <summary>One stored member of a <see cref="DetachedClassPlan"/>.</summary>
        internal sealed class DetachedSlot
        {
            internal string schemaKey = null!;
            /// <summary>The slot's construction path, <c>Class.schemaKey</c>.</summary>
            internal string path = null!;
            internal string memberId = null!;
            internal Member member = null!;
            internal DetachedSlotKind kind;
            internal TypeBinding? equalityType;
            internal InitializerBody? initializer;
            internal bool hasLiteralDefault;
            /// <summary>
            /// The literal default once read, when it is an immutable value
            /// every object can share; <see cref="UnreadDefault"/> until then.
            /// </summary>
            internal object? sharedDefault = UnreadDefault;
            /// <summary>
            /// A String default that names a text, as the row every object
            /// reads it through: its text follows the locale, so no read
            /// shares it. Null for any other slot.
            /// </summary>
            internal StringMemberValue? localizedDefault;
            /// <summary>List entry member and kind; null for other slots.</summary>
            internal Member? entryMember;
            internal DetachedSlotKind entryKind;
        }

        /// <summary>
        /// The slot layout a <see cref="NeoScriptObject"/> of one class uses.
        /// Built once per class and cleared with the constructor schema caches.
        /// </summary>
        internal sealed class DetachedClassPlan
        {
            internal NeoScriptObject.ConstructionSlots? spareSlots;
            // A schema change replaces the plan and its proven placement layouts together.
            internal Dictionary<(string, ulong), InlineLayout>? placements;
            internal bool directPlacement;
            internal bool hasInitializers;
            internal string classId = null!;
            internal ClassTypeInfo classTypeInfo = null!;
            internal RuntimeClassPlan runtimePlan = null!;
            internal DetachedSlot[] slots = null!;
            internal Dictionary<string, int> slotByKey = null!;
            /// <summary>The class declares a required constructor, so only a declared construction may build it.</summary>
            internal bool requiresConstructor;
            private NeoClassNode? classNode;

            /// <summary>The class's node, kept while the schema it was resolved from is.</summary>
            internal NeoClassNode ClassNode(NeoClient client) =>
                classNode is { live: true } node ? node : classNode = client.ResolveClassNode(classId);
        }

        /// <summary>
        /// The detached plan for <paramref name="classId"/>, or null when an
        /// instance must be built as rows from the start. A closed,
        /// non-generic class qualifies. Its scalars, single-selection enums
        /// and lookups, full Class values and ordered lists of those except
        /// lookups live in slots. Any other member keeps its default until a
        /// read or write of it makes the instance rows, so a class that
        /// computes such a member, or requires one with no default, keeps
        /// the eager construction path.
        /// </summary>
        internal static DetachedClassPlan? ResolveDetachedClassPlan(
            NeoClient client,
            string classId)
        {
            ConstructorSchemaCache cache = ConstructorSchemaCaches.GetOrCreateValue(client);
            lock (cache.gate)
            {
                if (cache.detachedPlans.TryGetValue(classId, out DetachedClassPlan? cached))
                    return cached;
            }
            DetachedClassPlan? plan = BuildDetachedClassPlan(client, classId);
            lock (cache.gate)
            {
                cache.detachedPlans[classId] = plan;
            }
            return plan;
        }

        private static DetachedClassPlan? BuildDetachedClassPlan(
            NeoClient client,
            string classId)
        {
            if (!client.TryGetClass(classId, out NeoSchemaClass? schemaClass)
                || schemaClass!.IsAbstract
                || client.TryResolveSchemaClassAllowedOwnership(classId, out NeoValueOwnership allowed)
                    && allowed == NeoValueOwnership.Asset)
            {
                return null;
            }
            RuntimeClassPlan runtimePlan;
            try
            {
                runtimePlan = ResolveRuntimeClassPlan(client, classId);
            }
            catch (Exception error) when (error is InvalidOperationException or CircularInheritanceError)
            {
                return null;
            }
            if (runtimePlan.genericEnv.Count != 0)
                return null;
            var slots = new List<DetachedSlot>(runtimePlan.schema.Count);
            bool unslotted = false;
            foreach (MergedSchemaEntry entry in runtimePlan.schema)
            {
                Member member = runtimePlan.membersBySchemaKey[entry.schemaKey];
                if (!IsStoredConstructorMember(member))
                    continue;
                if (client.ChildOwnership(member, NeoValueOwnership.Session) != NeoValueOwnership.Session)
                    return null;
                // Stored listeners must be installed before the first mutation.
                if (member.ChainDefault is { changeListeners: not null } or { changeListenerEndpoints: not null })
                    return null;
                InitializerBody? initializer = InitializerOf(member);
                var slot = new DetachedSlot
                {
                    schemaKey = entry.schemaKey,
                    path = $"{classId}.{entry.schemaKey}",
                    memberId = entry.memberId,
                    member = member,
                    initializer = initializer,
                    hasLiteralDefault = initializer is null && HasExplicitDefaultValue(member),
                };
                if (!TryClassifyDetachedSlot(client, slot))
                {
                    // A member no slot holds keeps its class default, and the
                    // first read or write of it makes the object rows. An
                    // initializer would run at construction, and a required
                    // member with no default must be assigned. A default graph
                    // that holds an initializer row runs it at construction
                    // too, where constructor parameters are in scope. A
                    // multi-selection is built as rows from the start.
                    if (initializer is not null
                        || !slot.hasLiteralDefault && member.Requirement == NeoMemberRequirementKind.Required
                        || slot.hasLiteralDefault && DefaultGraphHasInitializer(client, member)
                        || member is EnumMember { Selection: NeoMemberSelectionKind.Multi }
                        || member is LookupMember { Selection: NeoMemberSelectionKind.Multi })
                    {
                        return null;
                    }
                    unslotted = true;
                    continue;
                }
                // A computed Class or List default would build rows of its
                // own; only leaf initializers evaluate into a slot.
                if (initializer is not null && slot.kind != DetachedSlotKind.Leaf)
                    return null;
                if (slot.hasLiteralDefault
                    && member is StringMember { defaultValue: StringMemberValueBase text }
                    && text.neoLocalizationMode != NeoStringLocalizationMode.Literal)
                {
                    slot.localizedDefault = (StringMemberValue)MemberValueFactory.CreateFromDefault(member, string.Empty, default, default)!;
                }
                slots.Add(slot);
            }
            // A list alias must never follow a field replacement when another
            // member forces attachment. Leave such lists in the row defaults
            // and materialize on first access, just like other unslotted fields.
            if (unslotted)
            {
                foreach (var slot in slots)
                    if (slot.kind is DetachedSlotKind.List or DetachedSlotKind.HashCollection && !slot.hasLiteralDefault
                        && slot.member.Requirement == NeoMemberRequirementKind.Required)
                        return null;
                slots.RemoveAll(slot => slot.kind is DetachedSlotKind.List or DetachedSlotKind.HashCollection);
            }
            var slotByKey = new Dictionary<string, int>(slots.Count, StringComparer.Ordinal);
            for (int index = 0; index < slots.Count; index++)
                slotByKey.Add(slots[index].schemaKey, index);
            return new DetachedClassPlan
            {
                classId = classId,
                classTypeInfo = new ClassTypeInfo
                {
                    type = MemberKind.Class,
                    required = true,
                    classId = classId,
                },
                runtimePlan = runtimePlan,
                directPlacement = client.HasWorldKind(classId, "object")
                    && !client.ResolveClassNode(classId).Tracked && CanStagePlacement(client, runtimePlan),
                slots = slots.ToArray(),
                hasInitializers = slots.Exists(slot => slot.initializer != null),
                slotByKey = slotByKey,
                requiresConstructor = !string.IsNullOrEmpty(schemaClass.requiredConstructorId),
            };
        }

        // Snapshot values have no writable slots until a read or write
        // materializes them. They can still travel as children of a local.
        internal static NeoScriptObject CreateLocalClone(NeoClient client, NeoScriptAllocationTracker tracker, NeoClient.FlatClone snapshot)
        {
            var plan = snapshot.LocalPlan ??= LocalClonePlan(client, snapshot.Source.classId!);
            return new NeoScriptObject(client, plan, tracker) { flatClone = snapshot };
        }

        private static DetachedClassPlan LocalClonePlan(NeoClient client, string id)
        {
            var runtime = ResolveRuntimeClassPlan(client, id);
            runtime.clonePlan ??= new DetachedClassPlan
            {
                classId = id,
                classTypeInfo = new ClassTypeInfo { type = MemberKind.Class, required = true, classId = id },
                runtimePlan = runtime,
                slots = Array.Empty<DetachedSlot>(),
                slotByKey = new Dictionary<string, int>(),
            };
            return runtime.clonePlan;
        }

        private static bool CanStagePlacement(NeoClient client, RuntimeClassPlan plan)
        {
            // The placement coordinate is staged in the root store. A
            // Session-only position must be set before adopting the graph.
            if (!plan.membersBySchemaKey.TryGetValue("Position", out var position)
                || client.ChildOwnership(position, NeoValueOwnership.Save) != NeoValueOwnership.Save)
                return false;
            foreach (var (_, member) in plan.stored)
            {
                if (member is ClassMember { Payload: NeoMemberPayloadKind.Full, TypeArguments: null } field
                    && field.defaultValue?.value is null && InitializerOf(member) is null)
                    continue;
                if (member is ListMember list && list is not SetMember && list.defaultValue?.value is not { Length: > 0 })
                    continue;
                if (member is not (BoolMember or IntMember or FloatMember or StringMember or Vector2Member
                    or Vector2IntMember or Vector3Member or Vector3IntMember or ColorMember or SpriteMember or LookupMember or EnumMember))
                    return false;
            }
            return true;
        }

        internal sealed class InlineLayout
        {
            internal int Count, RootOffset, PositionOffset;
            // All instances of a layout share the same key index.
            internal readonly Dictionary<string, int> offsets = new();
            internal readonly List<(string key, Member member, int offset, int slot, MemberValue? literal)> fields = new();
            internal int CloneOffset, ChildrenOffset, TilesOffset;
            internal string? ScalarKey, CloneKey;
            internal int ScalarSlot = -1, CloneSlot = -1;
            internal bool HasOtherWrites;
            internal bool Valid;
        }

        private static (string, ulong) InlineKey(NeoScriptObject local)
        {
            ulong mask = 0;
            string childClass = "";
            if (local.SlotCount > 64)
                return default;
            for (int i = local.NextActiveSlot(0); i < local.SlotCount; i = local.NextActiveSlot(i + 1))
            {
                if (local.State(i) != NeoScriptObject.WrittenSlot || local.Slot(i) is null || local.plan.slots[i].member is not (IntMember or FloatMember or BoolMember or StringMember or ClassMember))
                    return default;
                var value = local.Slot(i);
                mask |= 1UL << i;
                if (value is NeoScriptObject child)
                {
                    if (local.plan.slots[i].member is not ClassMember || childClass != "" || child.flatClone == null || child.attachedId != null || child.constructorArgs != null)
                        return default;
                    childClass = child.plan.classId;
                }
                else if (local.plan.slots[i].kind != DetachedSlotKind.Leaf || local.plan.slots[i].schemaKey == "Position")
                    return default;
            }
            return (childClass, mask);
        }

        internal sealed class InlinePlacement
        {
            internal NeoClient client = null!;
            internal InlineLayout layout = null!;

            // Only a placement has an exclusive buffer. A clone template
            // belongs to every unopened instance, and never enters the pool.
            [ThreadStatic] private static Stack<InlinePlacement>? free;

            internal static InlinePlacement Rent(NeoClient client, InlineLayout layout, long first)
            {
                var result = free is { Count: > 0 } ? free.Pop() : new InlinePlacement();
                result.client = client;
                result.layout = layout;
                result.first = first;
                return result;
            }

            internal void Return()
            {
                if (layout == null || (free ??= new()).Count >= 256)
                    return;
                layout = null!;
                client = null!;
                Grid = null;
                pendingChild = null;
                pendingSnapshot = null;
                pendingView = null;
                scalar = null;
                childId = childKey = null;
                Position = null;
                Revision = -1;
                free.Push(this);
            }
            internal long first;
            internal long Revision;
            internal NeoClient.FlatClone? clone;
            internal NeoTileGridLookupCache? Grid;
            internal string? childKey;
            internal string? childId;
            internal (double x, double y, double z)? Position;
            internal NeoTimestamp positionUpdated;
            internal NeoClient.FlatClone? pendingSnapshot;
            internal NeoScriptObject? pendingChild;
            internal string? pendingKey => pendingSnapshot == null ? null : layout.CloneKey;
            internal NeoGeneratedClassValue? pendingView;
            internal string? scalarKey => scalar == null ? null : layout.ScalarKey;
            internal object? scalar;

            // The layout already records all explicit slots. Defaults have
            // no work to do until a reader needs the corresponding row.
            internal void Place(ObjectMemberValue placed, NeoScriptObject local)
            {
                if (layout.ScalarSlot >= 0 && local.Slot(layout.ScalarSlot) is double or bool)
                    scalar = local.Slot(layout.ScalarSlot);
                if (layout.CloneSlot >= 0 && local.Slot(layout.CloneSlot) is NeoScriptObject nested && nested.owner == local)
                {
                    pendingSnapshot = nested.flatClone;
                    pendingChild = nested;
                    nested.PlacementRow = placed;
                }
                if (layout.HasOtherWrites || layout.CloneSlot >= 0 && pendingSnapshot == null
                    || layout.ScalarSlot >= 0 && scalar == null)
                    Expand(client, placed, null, local);
            }

            // A placement usually starts with a single owned child. Keep that
            // edge inline until a second id needs a dictionary.
            private void Record(ObjectMemberValue parent, string key, string id)
            {
                if (childId == null && !parent.HasMaterializedMap)
                {
                    childKey = key;
                    childId = id;
                }
                else
                    parent.Materialized!.Add(key, id);
            }

            internal bool Expand(NeoClient client, ObjectMemberValue placed, string? requested, NeoScriptObject? local = null, bool departed = false)
            {
                if (requested != null && placed.StoredFieldId(requested, expand: false) != null)
                    return false;
                if (clone != null)
                    return clone.Expand(client, placed, requested, departed: departed);
                var now = placed.createdAt;
                if (local == null && Position is { } point && requested is null or "Position")
                {
                    var schema = ResolveRuntimeClassPlan(client, placed.classId!);
                    var position = new Vector3MemberValue
                    {
                        id = IdAt(first + layout.PositionOffset),
                        value = new NeoVector3Value { x = point.x, y = point.y, z = point.z },
                        createdAt = now,
                        updatedAt = positionUpdated,
                        mapKey = client.ResolveCreatedValueMapKey(schema.membersBySchemaKey["Position"], placed.mapKey, placed.classId),
                    };
                    client.InstallPrivate(NeoValueOwnership.Save, position, departed);
                    Record(placed, "Position", position.id);
                    Position = null;
                    if (!departed)
                        Grid?.TrackPosition(placed, position.id);
                    if (requested != null)
                        return placed.StoredCount == layout.fields.Count + 1;
                }
                if (requested == null && local == null)
                    placed.Materialized!.EnsureCapacity(layout.fields.Count + 1);
                foreach (var field in layout.fields)
                {
                    if (local != null ? field.slot < 0 || field.key == pendingKey || field.key == scalarKey
                        : requested != null ? field.key != requested : placed.StoredFieldId(field.key, expand: false) != null)
                        continue;
                    MemberValue child;
                    if (field.literal is { } literal)
                    {
                        child = NeoClient.CloneValueRow(literal);
                        child.id = IdAt(first + field.offset);
                        child.createdAt = child.updatedAt = now;
                    }
                    else if (local != null && local.Slot(field.slot) is NeoScriptObject nested)
                    {
                        nested.attachedId = IdAt(first + layout.CloneOffset);
                        nested.tracker.Place(nested);
                        child = nested.flatClone!.Begin(client, nested.attachedId);
                    }
                    else if (local == null && pendingKey == field.key && pendingSnapshot != null)
                    {
                        child = pendingSnapshot.Begin(client, IdAt(first + layout.CloneOffset));
                        if (pendingChild is { } alias)
                        {
                            alias.PlacementRow = null;
                            alias.attachedId = child.id;
                            if (alias.tracker.Generation == alias.trackerGeneration && alias.tracker.ActiveExecutionCount > 0)
                                alias.tracker.Place(alias);
                            pendingChild = null;
                        }
                        pendingSnapshot = null;
                    }
                    else
                    {
                        object? raw = local == null ? scalar : local.Slot(field.slot);
                        child = MemberValueFactory.Create(field.member, raw, IdAt(first + field.offset), now, now);
                        if (local == null)
                            scalar = null;
                    }
                    child.mapKey = client.ResolveCreatedValueMapKey(field.member, placed.mapKey, placed.classId);
                    var store = client.ChildOwnership(field.member, NeoValueOwnership.Save);
                    if (child is ObjectMemberValue nestedRoot)
                    {
                        if (store != NeoValueOwnership.Save)
                        {
                            nestedRoot.inlineFields!.clone!.Expand(client, nestedRoot, null, store);
                            nestedRoot.inlineFields = null;
                        }
                        else
                            client.pendingFields.Add(child.id, nestedRoot);
                    }
                    client.InstallPrivate(store, child, departed);
                    Record(placed, field.key, child.id);
                    if (field.key == layout.CloneKey && child is ObjectMemberValue opened && pendingView is { } view)
                    {
                        pendingView = null;
                        if (!view.IsDisposed)
                            view.BindStoredChild(opened);
                    }
                    if (!departed && (field.offset == layout.ChildrenOffset || field.offset == layout.TilesOffset))
                        Grid?.TrackPlacementField(placed, child.id, field.offset == layout.ChildrenOffset);
                    if (requested != null)
                        break;
                }
                return placed.StoredCount == layout.fields.Count + 1;
            }
        }
        internal static bool CreatePacked(NeoScriptObject local, NSGetterEvaluator.Context context, string containerId,
            string? key, UnityEngine.Vector2Int origin, out ObjectMemberValue root)
        {
            root = null!;
            if (local.plan.placements is not { } layouts || !layouts.TryGetValue(InlineKey(local), out var layout) || !layout.Valid)
                return false;
            (double x, double y) cell = (origin.x, origin.y);
            long first = System.Threading.Interlocked.Add(ref rowIdCount, layout.Count) - layout.Count + 1;
            string rootId = IdAt(first + layout.RootOffset);
            var now = context.allocationTracker.ConstructionTimestamp;
            root = new ObjectMemberValue
            {
                id = rootId,
                createdAt = now,
                updatedAt = now,
                classId = local.plan.classId,
                containerId = containerId,
                mapKey = key,
            };
            var packed = InlinePlacement.Rent(local.client, layout, first);
            packed.Position = (cell.x, cell.y, 0);
            packed.positionUpdated = now;
            local.attachedId = root.id;
            context.allocationTracker.Place(local);
            root.inlineFields = packed;
            return true;
        }
        internal static string StageLocalPlacement(NeoScriptObject local, NeoWritePlan plan,
            NeoMemberListWritable list, (double x, double y) cell,
            NeoScript.NSGetterEvaluator.Context context)
        {
            var client = local.client;
            var key = InlineKey(local);
            var layouts = local.plan.placements ??= new();
            long start = rowIdCount;
            var staging = DetachedStaging.Rent(client, null, context.allocationTracker.ConstructionTimestamp);
            try
            {
                ObjectMemberValue root = staging.Stage(local);
                // The list determines storage only now, once placement is known.
                // All descendants are private scalars, empty collections or the
                // resolved fields of an independent clone. Stamp them in place.
                ArrayMemberValue container = list.value!;
                root.containerId = container.id;
                root.mapKey = client.AdoptedMapKey(plan, list.EntryMember, container);
                foreach (MemberValue row in staging.rows)
                    staging.byId.Add(row.id, row);
                bool hasPosition = root.value!.TryGetValue("Position", out var positionId);
                if (!hasPosition)
                {
                    positionId = NewRowId();
                    root.value.Add("Position", positionId);
                    staging.byId.Add(positionId, new Vector3MemberValue { id = positionId, createdAt = staging.now });
                }
                StageFields(root, local.plan.runtimePlan, NeoValueOwnership.Save);
                plan.Set(NeoValueOwnership.Save, root, explicitPartition: true);
                if (plan.Rows.Count != staging.byId.Count)
                    throw new InvalidOperationException("Local placement must own every staged row.");
                int version = plan.Version;
                using (client.ReadCandidate(plan))
                    list.PrepareFreshEntry(plan, container, root.id);
                if (version == plan.Version)
                    plan.FreshPlacementVersion = version;

                void StageFields(ObjectMemberValue parent, RuntimeClassPlan schema, NeoValueOwnership ownership)
                {
                    foreach (var field in parent.value!)
                    {
                        Member member = schema.membersBySchemaKey[field.Key];
                        var store = client.ChildOwnership(member, ownership);
                        MemberValue child = staging.byId[field.Value];
                        bool coordinate = child.id == positionId;
                        if ((!coordinate || hasPosition) && RefusesNullRow(client, member, child))
                            throw new InvalidOperationException($"Constructed required field '{field.Key}' has a null value.");
                        if (coordinate)
                        {
                            var position = (Vector3MemberValue)child;
                            position.value = new NeoVector3Value { x = cell.x, y = cell.y, z = position.value?.z ?? 0 };
                            position.updatedAt = staging.now;
                        }
                        child.mapKey = client.ResolveCreatedValueMapKey(member, parent.mapKey, parent.classId);
                        if (child is ObjectMemberValue { value: not null, classId: string id } nested)
                            StageFields(nested, ResolveRuntimeClassPlan(client, id), store);
                        plan.StagePlacementRow(store, child);
                    }
                }

                if (!string.IsNullOrEmpty(key.Item1) && rowIdCount - start == root.value.Count + 1 && !layouts.ContainsKey(key) && hasPosition && version == plan.Version && staging.children.Count <= 1)
                {
                    var offsets = new Dictionary<string, int>(root.value!.Count + 1);
                    for (int i = 0; i <= root.value.Count; i++)
                        offsets.Add(IdAt(start + i + 1), i);
                    int Offset(string id) => offsets.GetValueOrDefault(id, -1);
                    bool empty = root.value!.TryGetValue("PlacementTiles", out var tiles) && staging.byId[tiles] is ArrayMemberValue { value: { Length: 0 } }
                        && root.value.TryGetValue("Children", out var kids) && staging.byId[kids] is ArrayMemberValue { value: { Length: 0 } }
                        && staging.byId[positionId!] is Vector3MemberValue { value: { z: 0 } };
                    var shape = new InlineLayout
                    {
                        Count = (int)(rowIdCount - start),
                        RootOffset = Offset(root.id),
                        PositionOffset = Offset(positionId!),
                        CloneOffset = staging.children.Count > 0 ? Offset(staging.children[0].row.id) : 0,
                        Valid = empty
                    };
                    shape.offsets.Add("Position", shape.PositionOffset);
                    // A layout describes one set of assigned slots in one schema.
                    // A computed default can depend on current state and must run normally.
                    foreach (var (_, member) in local.plan.runtimePlan.stored)
                        if (InitializerOf(member) != null || member.valueId != null || member is LookupMember { } && member.Storage != NeoMemberStorage.Session)
                            shape.Valid = false;
                    foreach (var (name, id) in root.value!)
                    {
                        if (!shape.Valid || name == "Position")
                            continue;
                        var member = local.plan.runtimePlan.membersBySchemaKey[name];
                        int offset = Offset(id);
                        if (offset < 0 || offset >= shape.Count)
                        {
                            shape.Valid = false;
                            break;
                        }
                        shape.offsets.Add(name, offset);
                        if (local.plan.slotByKey.TryGetValue(name, out int slot) && local.State(slot) == NeoScriptObject.WrittenSlot)
                        {
                            shape.fields.Add((name, member, offset, slot, null));
                        }
                        else if (staging.byId[id] is ObjectMemberValue || staging.byId[id] is ArrayMemberValue { value: { Length: > 0 } })
                            shape.Valid = false;
                        else
                            shape.fields.Add((name, member, offset, -1, NeoClient.CloneValueRow(staging.byId[id])));
                    }
                    if (shape.CloneOffset < 0 || shape.Count != root.value.Count + 1 || shape.PositionOffset < 0 || shape.RootOffset < 0 || shape.fields.Count != root.value.Count - 1 || key.Item1 == "" ||
                        !root.value.TryGetValue("Enabled", out var enabled) || staging.byId[enabled] is not BoolMemberValue { value: true } ||
                        root.hasInstanceConstructorId || root.instanceVariantId != null || root.instanceAppliedVariantId != null || root.value.ContainsKey("assetValueId"))
                        shape.Valid = false;
                    foreach (var field in shape.fields)
                    {
                        if (field.slot < 0)
                            continue;
                        if (field.member is ClassMember)
                        {
                            shape.CloneKey = field.key;
                            shape.CloneSlot = field.slot;
                        }
                        else if (shape.ScalarSlot < 0 && field.member is IntMember or FloatMember or BoolMember
                            && client.ChildOwnership(field.member, NeoValueOwnership.Save) == NeoValueOwnership.Save)
                        {
                            shape.ScalarKey = field.key;
                            shape.ScalarSlot = field.slot;
                        }
                        else
                            shape.HasOtherWrites = true;
                        if (field.key is "Enabled" or "Children" or "PlacementTiles" ||
                            field.member is ClassMember && (field.offset != shape.CloneOffset ||
                                client.ChildOwnership(field.member, NeoValueOwnership.Save) != NeoValueOwnership.Save))
                            shape.Valid = false;
                    }
                    if (shape.Valid)
                    {
                        shape.ChildrenOffset = Offset(root.value["Children"]);
                        shape.TilesOffset = Offset(root.value["PlacementTiles"]);
                    }
                    layouts[key] = shape;

                }
                var children = staging.children.Count == 0 ? null : staging.children.ToArray();
                plan.AfterCommit(() =>
                {
                    if (children is not null)
                        foreach (var (child, row) in children)
                        {
                            child.attachedId = row.id;
                            NSGetterEvaluator.RememberAttachedObject(child, row.id, context);
                        }
                    local.attachedId = root.id;
                    NSGetterEvaluator.RememberAttachedObject(local, root.id, context);
                });
                return root.id;
            }
            finally
            {
                DetachedStaging.Return(staging);
            }
        }

        /// <summary>Whether any row reachable from <paramref name="member"/>'s literal default is computed.</summary>
        private static bool DefaultGraphHasInitializer(NeoClient client, Member member)
        {
            MemberValue? root = MemberValueFactory.CreateFromDefault(member, "detached-plan", default, default);
            if (root is null)
                return false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<MemberValue>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                MemberValue row = pending.Pop();
                if (row.init is not null)
                    return true;
                IEnumerable<string>? children = row switch
                {
                    ObjectMemberValue obj => obj.value?.Values,
                    ArrayMemberValue array => array.value,
                    _ => null,
                };
                if (children is null)
                    continue;
                foreach (string id in children)
                {
                    // Ids only; a literal string that names no row is skipped.
                    if (id is not null && seen.Add(id) && client.values.TryGetValue(id, out MemberValue? child))
                        pending.Push(child);
                }
            }
            return false;
        }

        /// <summary>Whether a slot can hold <paramref name="slot"/>'s member and its default; sets the slot's kinds.</summary>
        private static bool TryClassifyDetachedSlot(NeoClient client, DetachedSlot slot)
        {
            if (!TryClassifyDetachedMember(client, slot.member, out slot.kind))
                return false;
            switch (slot.member)
            {
                // A blank instance needs only its class plan. Authored rows
                // and constructor arguments retain their stored identities.
                case ClassMember classMember:
                    return !slot.hasLiteralDefault || classMember.defaultValue!.value is null
                        || classMember.defaultValue is ObjectMemberValueBase { value.Count: 0, classId: { } id, genericBindings: null }
                            && classMember.TryGetDeclaredClassId(out string declared) && declared == id;
                case DictionaryMember dictionary:
                    if (!slot.hasLiteralDefault || dictionary.defaultValue is not { value.Count: 0, comparer: null }
                        || !client.TryGetMember(dictionary.entryMemberId, out slot.entryMember)
                        || !IsLocalScalar(slot.entryMember)
                        || dictionary.keyMemberId is { } keyId
                            && (!client.TryGetMember(keyId, out Member? key) || !IsLocalScalar(key)))
                        return false;
                    slot.equalityType = NSGetterEvaluator.DictionaryKeyType(dictionary, client);
                    return true;
                case SetMember set:
                    if (!slot.hasLiteralDefault || set.defaultValue is not { value.Length: 0, comparer: null }
                        || !client.TryGetMember(set.entryMemberId, out slot.entryMember)
                        || !IsLocalScalar(slot.entryMember))
                        return false;
                    slot.equalityType = NSGetterEvaluator.CollectionKeyBinding(slot.entryMember, client);
                    return true;
                case ListMember listMember:
                    // A slot's default is an empty list, not entries or null.
                    if (slot.hasLiteralDefault && listMember.defaultValue!.value is not { Length: 0 })
                        return false;
                    // A list entry's lookup read resolves through the
                    // list's row, which a slot's entries don't have.
                    if (!client.TryGetMember(listMember.entryMemberId, out Member? entryMember)
                        || entryMember is ListMember or DictionaryMember or LookupMember
                        || !TryClassifyDetachedMember(client, entryMember, out slot.entryKind))
                    {
                        return false;
                    }
                    slot.entryMember = entryMember;
                    return true;
                default:
                    return true;
            }
        }

        // A mutable entry can escape through a second alias and needs the
        // storage owner's identity. Scalar entries have value semantics.
        private static bool IsLocalScalar(Member? member) =>
            member is BoolMember or IntMember or FloatMember or StringMember;

        private static bool TryClassifyDetachedMember(
            NeoClient client,
            Member member,
            out DetachedSlotKind kind)
        {
            switch (member)
            {
                case BoolMember:
                case IntMember:
                case FloatMember:
                case StringMember:
                case Vector2Member:
                case Vector2IntMember:
                case Vector3Member:
                case Vector3IntMember:
                case ColorMember:
                // A multi-selection can be mutated through a variable holding
                // it, which only a row tracks.
                case EnumMember enumMember
                    when enumMember.Selection != NeoMemberSelectionKind.Multi:
                case LookupMember lookupMember
                    when lookupMember.Selection != NeoMemberSelectionKind.Multi:
                    kind = DetachedSlotKind.Leaf;
                    return true;
                case ClassMember classMember
                    when classMember.TypeArguments is null
                        && classMember.Payload == NeoMemberPayloadKind.Full:
                    kind = DetachedSlotKind.Class;
                    return true;
                case SetMember or DictionaryMember:
                    kind = DetachedSlotKind.HashCollection;
                    return true;
                case ListMember listMember
                    when listMember is not SetMember && !client.IsUnorderedList(listMember):
                    kind = DetachedSlotKind.List;
                    return true;
                default:
                    kind = default;
                    return false;
            }
        }

        /// <summary>
        /// Builds a detached instance from already-evaluated constructor
        /// fields, or returns null when a field value cannot live in a slot
        /// (the caller then constructs rows from the same fields). Leaf
        /// initializers of unsupplied members run here, in schema order,
        /// exactly as the row path runs them.
        /// </summary>
        internal static NeoScriptObject? CreateDetached(
            DetachedClassPlan plan,
            IReadOnlyList<RuntimeConstructorField> fields,
            NSGetterEvaluator.Context constructionCtx,
            ConstructorChainArguments initializerArguments = default,
            string? constructedClassId = null)
        {
            var created = new NeoScriptObject(
                constructionCtx.client,
                plan,
                constructionCtx.allocationTracker);
            for (int fieldIndex = 0; fieldIndex < fields.Count; fieldIndex++)
            {
                RuntimeConstructorField field = fields[fieldIndex];
                // An omitted optional sprite and its null default have the
                // same stored representation. Keep the default in the row.
                int index = field.ResolveSlot(plan, out bool omit);
                if (omit)
                    continue;
                if (index < 0 || field.value != null && !TryStoreDetachedSlot(created, index, field.value, constructionCtx))
                {
                    ReleaseDetachedChildren(created);
                    return null;
                }
            }
            if (!plan.hasInitializers)
                return created;
            for (int index = 0; index < plan.slots.Length; index++)
            {
                DetachedSlot slot = plan.slots[index];
                if (slot.initializer is null
                    || created.State(index) != NeoScriptObject.DefaultSlot)
                {
                    continue;
                }
                object? produced = EvaluateInitializer(
                    constructionCtx.client,
                    constructionCtx,
                    initializerArguments,
                    constructedClassId,
                    slot.member,
                    slot.initializer,
                    genericEnv: null,
                    closureOwner: created);
                if (!TryStoreDetachedSlot(created, index, produced, constructionCtx))
                {
                    throw new InvalidOperationException(produced is null
                        ? $"Required constructor field '{slot.member.name}' received null."
                        : $"Cannot set {NeoDiagnostic.NameOf(slot.member)} {slot.member.id} from {NeoDiagnostic.NameOf(produced)}");
                }
            }
            return created;
        }

        /// <summary>
        /// A declared construction as a detached instance, in
        /// <see cref="ConstructDeclaredClassValueData"/>'s order: member
        /// initializers, the base chain and body against a detached
        /// <c>this</c>, then the call-site fields evaluated and applied, then
        /// the completeness check and the creation recipe. Anything that needs
        /// a row mid-construction (a write the slots cannot take, <c>this</c>
        /// escaping) materializes the instance, and the steps after it write
        /// through the row path exactly as the eager path does.
        /// </summary>
        internal static NeoScriptObject ConstructDetachedDeclared(
            NeoResolvedDeclaredConstructor resolved,
            DetachedClassPlan plan,
            object?[] argumentValues,
            IReadOnlyList<RuntimeConstructorField> fields,
            NSGetterEvaluator.Context ctx,
            Action<NSGetterEvaluator.Context, int>? evaluateFieldValues)
        {
            NeoClient client = resolved.client;
            ValidateBoxedConstructorArguments(resolved, argumentValues, ctx);
            int frame =
                EnterConstructionFrame(ctx, resolved.schemaClass.name, ref resolved.metadata.constructionFrames);
            try
            {
                object?[] positionalArguments = FillDeclaredArguments(resolved, argumentValues);
                ConstructorChainArguments initializerArguments = PrepareConstructorInitializerArguments(
                    client,
                    resolved.link,
                    positionalArguments,
                    resolved.genericEnv,
                    ctx);
                NeoScriptObject created = CreateDetached(
                    plan,
                    Array.Empty<RuntimeConstructorField>(),
                    ctx,
                    initializerArguments,
                    plan.classId)!;
                created.constructing = true;
                try
                {
                    RunDeclaredConstructorChain(
                        client,
                        resolved,
                        resolved.link,
                        positionalArguments,
                        created,
                        null,
                        ctx,
                        initializerArguments,
                        depth: 0);
                    var entry = new RuntimeConstructorField[1];
                    for (int index = 0; index < fields.Count; index++)
                    {
                        evaluateFieldValues?.Invoke(ctx, index);
                        entry[0] = fields[index];
                        ApplyDetachedConstructorFields(resolved, created, entry, ctx);
                    }
                    if (created.attachedId is null)
                        AssertDetachedRootIsComplete(resolved, created);
                    else
                        AssertDeclaredConstructorRootIsComplete(client, resolved, created.attachedId);
                    // Recording a row-typed argument may attach it, and with it
                    // this instance when the body adopted it.
                    created.constructorArgs = CollectConstructionProvenanceArgs(
                        client,
                        resolved,
                        argumentValues,
                        ctx,
                        deferLiterals: true,
                        detached: created);
                    created.constructor = resolved.link.record;
                    if (created.attachedId is not null
                        && client.TryGetConstructedRow(
                            created.attachedId,
                            out ObjectMemberValue? live,
                            out NeoValueOwnership ownership))
                    {
                        client.StampLiveConstructionProvenance(
                            live,
                            ownership,
                            created.constructor?.id,
                            SerializeConstructionProvenanceArgs(client, created.constructor, created.constructorArgs));
                    }
                }
                catch
                {
                    if (created.attachedId is string attached)
                        ReclaimFailedConstruction(client, attached, ctx);
                    else
                        ReleaseDetachedChildren(created);
                    throw;
                }
                finally
                {
                    created.constructing = false;
                    created.storedLists = null;
                }
                return created;
            }
            finally
            {
                ctx.ExitFunction(frame);
            }
        }

        /// <summary>
        /// Applies constructor fields to a detached <c>this</c>: each field
        /// that can stay in its slot does; the first that cannot materializes
        /// the instance, and it and the rest go through the row path.
        /// </summary>
        private static void ApplyDetachedConstructorFields(
            NeoResolvedDeclaredConstructor resolved,
            NeoScriptObject target,
            IReadOnlyList<RuntimeConstructorField> fields,
            NSGetterEvaluator.Context ctx)
        {
            for (int field = 0; field < fields.Count; field++)
            {
                RuntimeConstructorField supplied = fields[field];
                if (NeoInterfaceDispatch.Of(ctx.client).ClassAccessor(resolved.schemaClass.id, supplied.memberId, "set") is NSPropertyMember property)
                {
                    NSGetterEvaluator.WriteClassProperty(property, target, supplied.value, ctx);
                    continue;
                }
                if (target.attachedId is null)
                {
                    if (supplied.value is null
                        && resolved.membersBySchemaKey[supplied.schemaKey].Requirement == NeoMemberRequirementKind.Required)
                    {
                        throw new InvalidOperationException(
                            $"Constructor field '{supplied.schemaKey}' on '{resolved.schemaClass.name}' is required and cannot be null.");
                    }
                    if (target.plan.slotByKey.TryGetValue(supplied.schemaKey, out int index)
                        && TryStoreDetachedSlot(target, index, supplied.value, ctx))
                    {
                        continue;
                    }
                }
                var remaining = new List<RuntimeConstructorField>(fields.Count - field);
                for (int rest = field; rest < fields.Count; rest++)
                    remaining.Add(fields[rest]);
                ApplyDeclaredConstructorFields(
                    resolved.client,
                    resolved,
                    NSGetterEvaluator.AttachDetached(target, ctx),
                    remaining,
                    ctx);
                return;
            }
        }

        private static void AssertDetachedRootIsComplete(
            NeoResolvedDeclaredConstructor resolved,
            NeoScriptObject created)
        {
            DetachedSlot[] slots = created.plan.slots;
            for (int index = 0; index < slots.Length; index++)
            {
                DetachedSlot slot = slots[index];
                if (created.State(index) != NeoScriptObject.DefaultSlot
                    || slot.hasLiteralDefault
                    || slot.member.Requirement != NeoMemberRequirementKind.Required)
                {
                    continue;
                }
                throw new InvalidOperationException(
                    $"Declared constructor for '{resolved.schemaClass.name}' left required member '{slot.schemaKey}'/'{slot.memberId}' unset. Assign it in the constructor body, give it a default, or pass it at the call site.");
            }
        }

        internal static bool AssignedLocalList(DetachedSlot slot, object? value, NSGetterEvaluator.Context ctx) =>
            slot.kind == DetachedSlotKind.List
            && (NSGetterEvaluator.AssignedListIdentity(value, (ListMember)slot.member, ctx) is not null
                || NSGetterEvaluator.IsUnboundMutableCollection(value, ctx));

        /// <summary>Whether <paramref name="value"/> is a list another detached slot handed out.</summary>
        internal static bool HoldsOtherDetachedSlot(NeoScriptObject target, int index, object? value) =>
            value is object?[] entries
            && TryGetDetachedCollectionOrigin(entries, out DetachedCollectionOrigin? origin)
            && !(ReferenceEquals(origin!.owner, target) && origin.index == index);

        /// <summary>
        /// Writes <paramref name="value"/> into a slot when it can stay
        /// detached: a leaf in the slot's stored shape, an unowned detached
        /// object of an assignable class, or a local list of those. Anything
        /// else returns false so the caller takes the row path, which owns
        /// every other conversion and error.
        /// </summary>
        internal static bool TryStoreDetachedSlot(
            NeoScriptObject target,
            int index,
            object? value,
            NSGetterEvaluator.Context ctx)
        {
            DetachedSlot slot = target.plan.slots[index];
            object? stored;
            if (value is null)
            {
                if (slot.member.Requirement == NeoMemberRequirementKind.Required)
                    return false;
                stored = null;
            }
            else if (slot.kind == DetachedSlotKind.List)
            {
                if (value is not object?[] entries
                    || !NSGetterEvaluator.IsLocalCollection(entries, ctx))
                {
                    return false;
                }
                // The slot's own list, assigned back, stays the list its aliases name.
                if (TryGetDetachedCollectionOrigin(entries, out var held)
                    && ReferenceEquals(held!.owner, target) && held.index == index)
                    return true;
                var copy = new object?[entries.Length];
                for (int entry = 0; entry < entries.Length; entry++)
                {
                    if (!TryNormalizeDetachedValue(
                            target,
                            slot.entryMember!,
                            slot.entryKind,
                            entries[entry],
                            bareId: false,
                            out copy[entry]))
                    {
                        return false;
                    }
                }
                if (!TryAdoptDetachedEntries(target, copy))
                    return false;
                ReleaseDetachedSlot(target, index);
                SetDetachedArray(target, index, copy);
                if (target.constructing)
                    (target.storedLists ??= new object?[target.SlotCount])[index] = entries;
                target.MarkWritten(index);
                return true;
            }
            else if (!TryNormalizeDetachedValue(target, slot.member, slot.kind, value, bareId: true, out stored, ctx)
                || stored is NeoScriptObject child && !TryAdoptDetachedChild(target, child))
            {
                return false;
            }
            ReleaseDetachedSlot(target, index);
            SetDetachedLeaf(target, index, stored);
            target.MarkWritten(index);
            return true;
        }

        /// <summary>
        /// Appends one entry to a List slot. The slot's entries move into a
        /// pooled buffer on the first append, so a loop of appends is linear;
        /// the next read, or the end of the running execution, seals it back
        /// into an exact array.
        /// </summary>
        internal static bool TryAddDetachedListEntry(
            NeoScriptObject target,
            int index,
            object? entry)
        {
            DetachedSlot slot = target.plan.slots[index];
            if (slot.kind != DetachedSlotKind.List
                || target.State(index) == NeoScriptObject.DefaultSlot && !slot.hasLiteralDefault
                || !TryNormalizeDetachedValue(
                    target,
                    slot.entryMember!,
                    slot.entryKind,
                    entry,
                    bareId: false,
                    out object? stored)
                || stored is NeoScriptObject child && !TryAdoptDetachedChild(target, child))
            {
                return false;
            }
            ref object? value = ref target.Slot(index);
            if (value is not ListBuffer buffer)
            {
                buffer = ListBuffers.Rent();
                if (value is object?[] entries)
                {
                    if (target.IsArrayExposed(index))
                        TryGetDetachedCollectionOrigin(entries, out buffer.origin);
                    NeoScript.NSGetterEvaluator.InvalidateEnumeration(entries);
                    buffer.AddRange(entries);
                }
                value = buffer;
                target.tracker.NoteListBuffer(target);
            }
            buffer.Add(stored);
            target.MarkWritten(index);
            return true;
        }

        /// <summary>
        /// Whether an index write of <paramref name="value"/> into
        /// <paramref name="entries"/> can stay in its slot. Object entries
        /// change owners, so the array must be the slot's current one and the
        /// value must be able to join it; <paramref name="value"/> becomes the
        /// entry the slot stores.
        /// </summary>
        internal static bool TryPrepareDetachedListEntry(DetachedCollectionOrigin origin, object?[] entries, ref object? value)
        {
            NeoScriptObject target = origin.owner;
            DetachedSlot slot = target.plan.slots[origin.index];
            if (slot.kind != DetachedSlotKind.List || slot.entryKind != DetachedSlotKind.Class)
                return true;
            if (!ReferenceEquals(target.Slot(origin.index), entries)
                || !TryNormalizeDetachedValue(target, slot.entryMember!, slot.entryKind, value, bareId: false, out object? stored))
            {
                return false;
            }
            if (stored is NeoScriptObject child)
            {
                // An adoption that would close a cycle is the row path's to report.
                for (NeoScriptObject? cursor = target; cursor is not null; cursor = cursor.owner)
                {
                    if (cursor == child)
                        return false;
                }
            }
            value = stored;
            return true;
        }

        /// <summary>
        /// Stores a prepared entry at <paramref name="entry"/>: the entry it
        /// replaces leaves the slot's graph and the new one joins it.
        /// </summary>
        internal static void ReplaceDetachedListEntry(DetachedCollectionOrigin origin, object?[] entries, int entry, object? value)
        {
            NeoScriptObject target = origin.owner;
            if (target.plan.slots[origin.index].entryKind != DetachedSlotKind.Class)
            {
                entries[entry] = value;
                return;
            }
            if (entries[entry] is NeoScriptObject previous)
                previous.owner = null;
            if (value is NeoScriptObject child)
                TryAdoptDetachedChild(target, child);
            entries[entry] = value;
        }

        /// <summary>Seals every List slot of <paramref name="target"/> still holding a buffer.</summary>
        internal static void SealDetachedLists(NeoScriptObject target)
        {
            for (int index = 0; index < target.SlotCount; index++)
            {
                if (target.Slot(index) is ListBuffer)
                    DetachedArray(target, index);
            }
        }

        private sealed class ListBuffer : List<object?>
        {
            /// <summary>The slot's origin when a read already handed its list out.</summary>
            internal DetachedCollectionOrigin? origin;
        }

        /// <summary>
        /// Append buffers, per thread. A buffer returns once its slot seals,
        /// so steady-state appends allocate only the sealed array.
        /// </summary>
        private static class ListBuffers
        {
            private const int MaxPooled = 16;
            private const int MaxPooledCapacity = 1024;

            [ThreadStatic]
            private static Stack<ListBuffer>? free;

            internal static ListBuffer Rent() =>
                free is { Count: > 0 } ? free.Pop() : new ListBuffer();

            internal static void Return(ListBuffer buffer)
            {
                buffer.Clear();
                buffer.origin = null;
                free ??= new Stack<ListBuffer>();
                if (free.Count < MaxPooled && buffer.Capacity <= MaxPooledCapacity)
                    free.Push(buffer);
            }
        }

        /// <summary>
        /// Links a local collection to its field so aliases follow the owner
        /// when it moves into storage.
        /// </summary>
        internal sealed class DetachedCollectionOrigin
        {
            internal readonly NeoScriptObject owner;
            internal readonly int index;
            /// <summary>
            /// The list the aliases share once the slot stops holding it: its
            /// own contents after a replacement, or the field's row after the
            /// owner attached.
            /// </summary>
            internal NSGetterEvaluator.RuntimeListIdentity? released;

            internal void Changed()
            {
                if (owner.attachedId is null)
                    owner.MarkWritten(index);
            }

            internal DetachedCollectionOrigin(NeoScriptObject owner, int index)
            {
                this.owner = owner;
                this.index = index;
            }
        }

        private static readonly ConditionalWeakTable<object?[], DetachedCollectionOrigin> DetachedCollectionOrigins = new();

        internal static DetachedCollectionOrigin? HashCollectionOrigin(object? value) => value switch
        {
            RuntimeSet set => set.origin,
            RuntimeDictionary map => map.origin,
            _ => null,
        };

        internal static bool TryGetDetachedCollectionOrigin(object entries, out DetachedCollectionOrigin? origin)
        {
            if (entries is object?[] array)
            {
                if (!DetachedCollectionOrigins.TryGetValue(array, out origin))
                    return false;
                if (origin.released is not { } released)
                    return true;
                DetachedCollectionOrigins.Remove(array);
                NSGetterEvaluator.JoinRuntimeList(array, released);
                origin = null;
                return false;
            }
            origin = HashCollectionOrigin(entries);
            return origin is not null;
        }

        /// <summary>Stores a slot's array; its origin is recorded once a read hands it out.</summary>
        internal static object?[] SetDetachedArray(NeoScriptObject target, int index, object?[] entries)
        {
            target.Slot(index) = entries;
            target.ClearArrayExposed(index);
            return entries;
        }

        /// <summary>Stores a leaf slot's value.</summary>
        internal static void SetDetachedLeaf(NeoScriptObject target, int index, object? value)
        {
            target.Slot(index) = value;
            target.ClearArrayExposed(index);
        }

        /// <summary>
        /// A slot's value on its way out to a reader. The first read of the
        /// slot's current array records its origin; an array no read handed
        /// out has no alias to track, so a store records nothing.
        /// </summary>
        internal static object? ExposeDetachedValue(NeoScriptObject target, int index, object? value)
        {
            if (value is RuntimeDictionary map)
                map.origin ??= new DetachedCollectionOrigin(target, index);
            else if (value is RuntimeSet set)
                set.origin ??= new DetachedCollectionOrigin(target, index);
            else if (value is object?[] entries && target.MarkArrayExposed(index)
                // A slot the bits cannot track keeps the origin its array has.
                && (index < 64 || !DetachedCollectionOrigins.TryGetValue(entries, out _)))
            {
                DetachedCollectionOrigins.AddOrUpdate(entries, new DetachedCollectionOrigin(target, index));
                // A List slot holds its own copy, first handed out here, so
                // no variable can have remembered it as a plain list.
                if (target.plan.slots[index].kind != DetachedSlotKind.List)
                    NSGetterEvaluator.NoteCollectionAlias();
            }
            return value;
        }

        /// <summary>
        /// A leaf slot's current value in row form. A single enum option or
        /// lookup id stays bare until an array is needed for a script enum
        /// read or for attachment. The slot keeps that array's identity.
        /// </summary>
        internal static object? DetachedLeaf(NeoScriptObject target, int index)
        {
            ref object? value = ref target.Slot(index);
            if (value is string id && target.plan.slots[index].member is EnumMember or LookupMember)
                value = new object?[] { id };
            return value;
        }

        /// <summary>The current array of a slot: a List's entries, rebuilt after appends, or a leaf's array.</summary>
        internal static object?[]? DetachedArray(NeoScriptObject target, int index)
        {
            if (target.Slot(index) is ListBuffer buffer)
            {
                object?[] sealedEntries = SetDetachedArray(target, index, buffer.ToArray());
                if (buffer.origin is { } origin && target.MarkArrayExposed(index))
                    DetachedCollectionOrigins.Add(sealedEntries, origin);
                ListBuffers.Return(buffer);
                return sealedEntries;
            }
            return DetachedLeaf(target, index) as object?[];
        }

        private static bool TryNormalizeDetachedValue(
            NeoScriptObject target,
            Member member,
            DetachedSlotKind kind,
            object? value,
            bool bareId,
            out object? stored,
            NSGetterEvaluator.Context? context = null)
        {
            stored = null;
            if (value is null)
                return member.Requirement != NeoMemberRequirementKind.Required;
            switch (kind)
            {
                case DetachedSlotKind.Class:
                    // A constructor still running keeps its own root.
                    if (value is not NeoScriptObject { attachedId: null, constructing: false } child
                        || child == target
                        || !target.client.SlotNamesClass((ClassMember)member, child.plan.classId))
                    {
                        return false;
                    }
                    // A getter's result stays the getter's: the slot takes a
                    // copy, as a stored member takes a copy of its rows.
                    if (child.sharedGetterResult)
                    {
                        // The copy reads every field, so a getter making it
                        // hears a later write to the original.
                        if (target.client.IsCapturingGetterReads)
                            child.NoteSharedRead();
                        child = CopyDetached(child, target.tracker);
                    }
                    else if (child.owner is not null)
                        return false;
                    stored = child;
                    return true;
                case DetachedSlotKind.Leaf:
                    return TryNormalizeDetachedLeaf(target, member, value, bareId, out stored, context);
                default:
                    return false;
            }
        }

        /// <summary>
        /// A detached copy of <paramref name="source"/> and every object it
        /// owns, holding the same values in the same slot states.
        /// </summary>
        private static NeoScriptObject CopyDetached(NeoScriptObject source, NeoScriptAllocationTracker tracker)
        {
            var copy = new NeoScriptObject(source.client, source.plan, tracker)
            {
                flatClone = source.flatClone,
                constructorArgs = source.constructorArgs,
                constructor = source.constructor,
            };
            copy.CopySlotStates(source);
            for (int index = 0; index < source.SlotCount; index++)
            {
                switch (source.Slot(index))
                {
                    case object?[] entries when source.plan.slots[index].kind == DetachedSlotKind.List:
                        copy.Slot(index) = CopyDetachedEntries(entries, copy);
                        break;
                    case List<object?> buffer:
                        copy.Slot(index) = CopyDetachedEntries(buffer.ToArray(), copy);
                        break;
                    case object value:
                        copy.Slot(index) = CopyDetachedValue(value, copy);
                        break;
                }
            }
            return copy;
        }

        private static object?[] CopyDetachedEntries(object?[] entries, NeoScriptObject owner)
        {
            var copies = new object?[entries.Length];
            for (int entry = 0; entry < entries.Length; entry++)
                copies[entry] = CopyDetachedValue(entries[entry], owner);
            return copies;
        }

        private static object? CopyDetachedValue(object? value, NeoScriptObject owner)
        {
            switch (value)
            {
                case RuntimeSet or RuntimeDictionary:
                    return NSGetterEvaluator.CopyScalarCollection(value);
                case NeoScriptObject child:
                    NeoScriptObject childCopy = CopyDetached(child, owner.tracker);
                    childCopy.owner = owner;
                    return childCopy;
                case NeoVector3Value vector3:
                    NeoVector3Value vector3Copy = CloneVector3(vector3)!;
                    vector3Copy.detachedOwner = owner;
                    return vector3Copy;
                case NeoVector2Value vector2:
                    NeoVector2Value vector2Copy = CloneVector2(vector2)!;
                    vector2Copy.detachedOwner = owner;
                    return vector2Copy;
                case NeoColorValue color:
                    NeoColorValue colorCopy = CloneColor(color)!;
                    colorCopy.detachedOwner = owner;
                    return colorCopy;
                case object?[] selection:
                    return (object?[])selection.Clone();
                default:
                    return value;
            }
        }

        /// <summary>
        /// The value a leaf row built from <paramref name="value"/> reads back
        /// as: numbers as double, strings verbatim (runtime writes are literal),
        /// an enum as a fresh one-option array, vectors and colors as a copy owned
        /// by <paramref name="target"/>, as a row copies the written payload.
        /// Ints must be integral, as the row's shape check requires. A lookup
        /// stores the selected ids its row holds. With <paramref name="bareId"/>,
        /// a single option or id stays a bare string until
        /// <see cref="DetachedLeaf"/> reads it.
        /// </summary>
        private static bool TryNormalizeDetachedLeaf(
            NeoScriptObject target,
            Member member,
            object value,
            bool bareId,
            out object? stored,
            NSGetterEvaluator.Context? context = null)
        {
            stored = null;
            // Scalars first: they are most of what scripts assign.
            switch (member)
            {
                case BoolMember when value is bool:
                case StringMember when value is string:
                    stored = value;
                    return true;
                // A NeoScript number is already the boxed double a row reads back.
                case FloatMember when value is double:
                case IntMember when value is double number && NeoScriptValueMarshaller.IsIntegralNumber(number):
                    stored = value;
                    return true;
                case IntMember when NeoScriptValueMarshaller.IsIntegralNumber(value):
                case FloatMember when value is int or float:
                    stored = NSGetterEvaluator.Box(Convert.ToDouble(value));
                    return true;
                case Vector3Member when value is NeoVector3Value vector3:
                case Vector3IntMember when value is NeoVector3Value intVector3
                    && NeoVectorValues.IsInt(intVector3.x)
                    && NeoVectorValues.IsInt(intVector3.y)
                    && NeoVectorValues.IsInt(intVector3.z):
                    NeoVector3Value vector3Copy = CloneVector3((NeoVector3Value)value)!;
                    vector3Copy.detachedOwner = target;
                    stored = vector3Copy;
                    return true;
                case Vector2Member when value is NeoVector2Value:
                case Vector2IntMember when value is NeoVector2Value vector2
                    && NeoVectorValues.IsInt(vector2.x)
                    && NeoVectorValues.IsInt(vector2.y):
                    NeoVector2Value vector2Copy = CloneVector2((NeoVector2Value)value)!;
                    vector2Copy.detachedOwner = target;
                    stored = vector2Copy;
                    return true;
                case ColorMember when value is NeoColorValue color:
                    NeoColorValue colorCopy = CloneColor(color)!;
                    colorCopy.detachedOwner = target;
                    stored = colorCopy;
                    return true;
                case EnumMember when value is object?[] { Length: 1 } options && options[0] is string option:
                    stored = bareId ? option : new object?[] { option };
                    return true;
                case LookupMember lookupMember:
                    // A single reference, the usual case, needs no id array
                    // to copy from.
                    if (LookupValueId(value) is { Length: > 0 } singleId)
                    {
                        stored = bareId ? singleId : new object?[] { singleId };
                        return true;
                    }
                    string[] ids;
                    try
                    {
                        ids = ConstructorLookupIds(value, lookupMember, context);
                    }
                    catch (InvalidOperationException)
                    {
                        return false;
                    }
                    var selection = new object?[ids.Length];
                    Array.Copy(ids, selection, ids.Length);
                    stored = selection;
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Makes <paramref name="target"/> own <paramref name="child"/> unless
        /// that would close a cycle, which the row path reports.
        /// </summary>
        private static bool TryAdoptDetachedChild(NeoScriptObject target, NeoScriptObject child)
        {
            for (NeoScriptObject? cursor = target; cursor is not null; cursor = cursor.owner)
            {
                if (cursor == child)
                    return false;
            }
            if (target.sharedGetterResult)
                child.ShareGetterResult();
            child.owner = target;
            return true;
        }

        private static bool TryAdoptDetachedEntries(NeoScriptObject target, object?[] entries)
        {
            for (int index = 0; index < entries.Length; index++)
            {
                if (entries[index] is not NeoScriptObject child)
                    continue;
                if (child.owner is not null || !TryAdoptDetachedChild(target, child))
                {
                    // A repeated entry would have two owners; undo this pass.
                    for (int undo = 0; undo < index; undo++)
                    {
                        if (entries[undo] is NeoScriptObject adopted)
                            adopted.owner = null;
                    }
                    return false;
                }
            }
            return true;
        }

        /// <summary>Drops the ownership a slot's previous value held.</summary>
        private static void ReleaseDetachedSlot(NeoScriptObject target, int index)
        {
            if (target.storedLists is { } stored)
                stored[index] = null;
            ref object? value = ref target.Slot(index);
            if (value is NeoScriptObject previous)
            {
                previous.owner = null;
            }
            else if (value is RuntimeSet set)
                set.origin = null;
            else if (value is RuntimeDictionary map)
                map.origin = null;
            else if (value is object?[] entries)
            {
                ReleaseDetachedEntries(entries);
                if (target.plan.slots[index].kind == DetachedSlotKind.List
                    && HeldListOrigin(target, index, entries) is { } origin)
                    ReleaseDetachedList(target, origin, entries);
            }
            else if (value is ListBuffer buffer)
            {
                ReleaseDetachedEntries(buffer);
                if (buffer.origin is null && target.client.HasDetachedListCall(target, index))
                    buffer.origin = new DetachedCollectionOrigin(target, index);
                if (buffer.origin is { } held)
                    ReleaseDetachedList(target, held, buffer.ToArray());
                value = null;
                ListBuffers.Return(buffer);
            }
            else if (target.State(index) == NeoScriptObject.DefaultSlot
                && target.plan.slots[index].kind == DetachedSlotKind.List
                && target.client.HasDetachedListCall(target, index))
            {
                // A literal default list no read has made yet is empty.
                ReleaseDetachedList(target, new DetachedCollectionOrigin(target, index), new object?[0]);
            }
        }

        /// <summary>The origin of a List slot's array when an alias or a running call holds it, or null.</summary>
        internal static DetachedCollectionOrigin? HeldListOrigin(NeoScriptObject target, int index, object?[] entries)
        {
            if (target.IsArrayExposed(index) && TryGetDetachedCollectionOrigin(entries, out var origin))
                return origin;
            return target.client.HasDetachedListCall(target, index) ? new DetachedCollectionOrigin(target, index) : null;
        }

        /// <summary>Leaves a replaced slot's aliases its contents, as one local list.</summary>
        private static void ReleaseDetachedList(NeoScriptObject target, DetachedCollectionOrigin origin, object?[] entries)
        {
            ReleaseDetachedOrigin(target.client, origin, entries);
            NSGetterEvaluator.NoteCollectionAlias();
        }

        /// <summary>Joins every array <paramref name="origin"/>'s slot handed out to one list, which the caller may bind to a row.</summary>
        internal static NSGetterEvaluator.RuntimeListIdentity ReleaseDetachedOrigin(NeoClient client, DetachedCollectionOrigin origin, object?[] entries)
        {
            DetachedCollectionOrigins.Remove(entries);
            client.ReleasedDetachedLists = true;
            client.KeepCalledDetachedList(origin.owner, origin.index, entries);
            return origin.released = NSGetterEvaluator.ReleasedRuntimeList(entries);
        }

        /// <summary>The row of the List field <paramref name="target"/>'s body last stored <paramref name="value"/> in, or null.</summary>
        private static string? StoredListRow(NeoScriptObject? target, object? value)
        {
            int index = target?.storedLists is { } stored && value is object?[]? Array.IndexOf(stored, value) : -1;
            return index >= 0 && target!.TryGetValue(target.plan.slots[index].schemaKey, out object? id) ? id as string : null;
        }

        private static void ReleaseDetachedEntries(IReadOnlyList<object?> entries)
        {
            for (int index = 0; index < entries.Count; index++)
            {
                if (entries[index] is NeoScriptObject previousEntry)
                    previousEntry.owner = null;
            }
        }

        private static void ReleaseDetachedChildren(NeoScriptObject target)
        {
            for (int index = 0; index < target.SlotCount; index++)
                ReleaseDetachedSlot(target, index);
        }

        /// <summary>
        /// Materializes a detached root and every detached object it owns as
        /// one staged Session graph: written slots are supplied values,
        /// untouched members get their ordinary class defaults, and the graph
        /// is prepared and published once.
        /// </summary>
        internal static string MaterializeDetached(
            NeoScriptObject root,
            NSGetterEvaluator.Context? scopeCtx,
            NSGetterEvaluator.Context? aliasContext)
        {
            NeoClient client = root.client;
            DetachedStaging staging = DetachedStaging.Rent(
                client,
                scopeCtx,
                scopeCtx?.allocationTracker.ConstructionTimestamp ?? NeoTimestamp.Now());
            try
            {
                ObjectMemberValue rootRow = staging.Stage(root);
                List<MemberValue>? placedImports = root.flatClone is not null ? null : PrepareConstructedGraph(
                    client,
                    rootRow,
                    staging.rows,
                    staging.scope,
                    // A constructor still running may not have set every member yet.
                    requireCompleteRoot: !root.constructing,
                    trustedMaterialization: true,
                    root.plan.runtimePlan);
                client.PublishConstructedSessionRows(staging.rows, trackGetterConstruction: !root.sharedGetterResult);
                if (placedImports is not null)
                    client.SetWritableValues(NeoValueOwnership.Session, placedImports);
                if (root.sharedGetterResult)
                {
                    foreach (MemberValue row in staging.rows)
                        client.ValueNode(row.id)!.sharedGetterResult = true;
                    root.NoteSharedMaterialized(staging.rows);
                }
                foreach ((NeoScriptObject value, ObjectMemberValue row) in staging.children)
                {
                    value.attachedId = row.id;
                    if (aliasContext is not null)
                        NSGetterEvaluator.RememberAttachedObject(value, row.id, aliasContext);
                }
                root.attachedId = rootRow.id;
                if (aliasContext is not null)
                {
                    NSGetterEvaluator.RememberAttachedObject(root, rootRow.id, aliasContext);
                    foreach ((NeoScriptObject value, _) in staging.children)
                        NSGetterEvaluator.BindExposedCollections(value, aliasContext);
                    NSGetterEvaluator.BindExposedCollections(root, aliasContext);
                }
                return rootRow.id;
            }
            finally
            {
                DetachedStaging.Return(staging);
            }
        }

        /// <summary>
        /// Stamps a declared construction's recipe, serializing its recorded
        /// arguments: on a staged row, or with <paramref name="live"/> set, on
        /// the row already in its store.
        /// </summary>
        private static void StampDetachedProvenance(
            NeoScriptObject value,
            ObjectMemberValue row,
            List<MemberValue> stagedRows)
        {
            if (value.constructorArgs is null)
                return;
            var args = SerializeConstructionProvenanceArgs(value.client, value.constructor, value.constructorArgs, stagedRows);
            NeoClient.StampConstructionProvenance(row, value.constructor?.id, args);
        }

        /// <summary>
        /// One materialization's staged rows, reused between materializations. A
        /// materialization nested inside another, or one too large to clear
        /// cheaply, gets its own. Nested detached objects stage through
        /// <see cref="ValueReference"/>.
        /// </summary>
        private sealed class DetachedStaging
        {
            private const int MaxPooledRows = 64;

            // Evaluation is single-threaded, so one free instance serves every client.
            private static DetachedStaging? free;

            internal readonly List<MemberValue> rows = new();
            /// <summary>Staged nested objects, attached once the graph publishes.</summary>
            internal readonly List<(NeoScriptObject value, ObjectMemberValue row)> children = new();
            internal readonly NeoConstructionScope scope;
            internal NeoTimestamp now;
            internal readonly Dictionary<string, MemberValue> byId = new();
            private Func<object?, NeoConstructorValueReference?>? valueReference;

            private DetachedStaging(NeoClient client, NSGetterEvaluator.Context? scopeCtx)
            {
                scope = new NeoConstructionScope(client, scopeCtx);
            }

            internal static DetachedStaging Rent(NeoClient client, NSGetterEvaluator.Context? scopeCtx, NeoTimestamp now)
            {
                DetachedStaging? staging = free;
                free = null;
                if (staging is null)
                    staging = new DetachedStaging(client, scopeCtx);
                else
                    staging.scope.Rebind(client, scopeCtx);
                staging.now = now;
                return staging;
            }

            internal static void Return(DetachedStaging staging)
            {
                if (staging.rows.Count > MaxPooledRows)
                    return;
                staging.rows.Clear();
                staging.byId.Clear();
                staging.children.Clear();
                // Pooled across clients, so it holds none between materializations.
                staging.scope.Rebind(null!, null);
                free = staging;
            }

            private Func<object?, NeoConstructorValueReference?> ValueReference =>
                valueReference ??= StageChild;

            private NeoConstructorValueReference? StageChild(object? value)
            {
                if (value is not NeoScriptObject child)
                    return null;
                ObjectMemberValue row = Stage(child);
                children.Add((child, row));
                return new NeoConstructorValueReference(row.id, null);
            }

            internal ObjectMemberValue Stage(NeoScriptObject value)
            {
                if (value.flatClone is { } clone)
                    return clone.Stage(value.client, rows);
                DetachedClassPlan plan = value.plan;
                var supplied = new Dictionary<string, string>(plan.slots.Length);
                for (int index = 0; index < plan.slots.Length; index++)
                {
                    if (value.State(index) != NeoScriptObject.WrittenSlot)
                        continue;
                    DetachedSlot slot = plan.slots[index];
                    string? childId = MaterializeRuntimeConstructorValue(
                        value.client,
                        slot.member,
                        slot.kind == DetachedSlotKind.List
                            ? DetachedArray(value, index)
                            : DetachedLeaf(value, index),
                        rows,
                        now,
                        // A leaf is a scalar, enum or lookup: none references a value.
                        slot.kind == DetachedSlotKind.Leaf ? NoValueReference : ValueReference,
                        plan.runtimePlan.genericEnv,
                        slot.path,
                        scope,
                        preserveOptionalNull: true);
                    if (childId is not null)
                        supplied[slot.schemaKey] = childId;
                }
                ObjectMemberValue row = CreateWritableClassValueRow(
                    value.client,
                    plan.classId,
                    supplied,
                    rows,
                    now,
                    scope,
                    plan.classId,
                    classPlan: plan.runtimePlan);
                StampDetachedProvenance(value, row, rows);
                rows.Add(row);
                return row;
            }
        }

        private static readonly Func<object?, NeoConstructorValueReference?> NoValueReference = _ => null;
    }
}
