// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Diagnostics.CodeAnalysis;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript.Hashing;
using JsonMember = NeoCompose.Runtime.Json.Member;
using DetachedClassPlan = NeoCompose.Runtime.NeoGeneratedTypesSupport.DetachedClassPlan;
using DetachedSlot = NeoCompose.Runtime.NeoGeneratedTypesSupport.DetachedSlot;
using DetachedSlotKind = NeoCompose.Runtime.NeoGeneratedTypesSupport.DetachedSlotKind;

namespace NeoCompose.Runtime.NeoScript
{
    /// <summary>
    /// The evaluator's side of <see cref="NeoScriptObject"/>: slot reads and
    /// writes for objects that are still detached, and the forwarding that
    /// turns an attached one back into its row's canonical record.
    /// </summary>
    public static partial class NSGetterEvaluator
    {
        /// <summary>
        /// True for an evaluator-local array: not a row's entry ids, and not a
        /// query result derived from them.
        /// </summary>
        internal static bool IsLocalCollection(object?[] entries, Context ctx) =>
            !ctx.TryRowReference(entries, out _)
            && DerivedEntryMember(entries) is null;

        /// <summary>
        /// The row id of <paramref name="value"/>, materializing its detached
        /// root first. A root materialized while the invocation that created
        /// it is still running joins that invocation's temporaries, exactly as
        /// a row-built constructor result does; one materialized later (a
        /// return to C#) is kept.
        /// </summary>
        internal static string AttachDetached(NeoScriptObject value, Context? ctx)
        {
            if (value.attachedId is string attached)
            {
                if (ctx is not null)
                    RememberAttachedObject(value, attached, ctx);
                return attached;
            }
            NeoScriptObject root = value.Root();
            NeoScriptAllocationTracker tracker = root.tracker;
            // A shared or escaped graph outlives the execution that makes it
            // rows, so its rows are not that execution's temporaries.
            bool live = !root.sharedGetterResult && !root.escaped && tracker.ActiveExecutionCount > 0
                && tracker.Generation == root.trackerGeneration;
            Context? scopeCtx = live && ctx?.allocationTracker == tracker ? ctx : null;
            string rootId;
            try
            {
                rootId = NeoGeneratedTypesSupport.MaterializeDetached(root, scopeCtx, ctx);
            }
            catch (Exception error)
                when (error is InvalidOperationException || error is ArgumentException)
            {
                throw new NSGetterRuntimeError($"Class constructor failed: {error.Message}", error);
            }
            if (live)
                tracker.RegisterSessionRoot(root.client, rootId);
            return value.attachedId!;
        }

        internal static void RememberAttachedObject(NeoScriptObject value, string id, Context ctx)
        {
            var ownership = ctx.client.TryGetValueOwnership(id, out var stored) ? stored : NeoValueOwnership.Session;
            if (ctx.TryRowReference(value, out var existing)
                && existing.valueId == id && existing.ownership == ownership)
                return;
            SetRowReference(ctx, value, new RowReference(id, ownership,
                value.plan.classId, value.plan.runtimePlan.factoryMember));
        }

        /// <summary>
        /// Binds each collection a script read from <paramref name="value"/>
        /// while it was detached to its field's new row, so a later
        /// replacement lets the script keep the old contents.
        /// </summary>
        internal static void BindExposedCollections(NeoScriptObject value, Context ctx)
        {
            for (int index = 0; index < value.SlotCount; index++)
            {
                if (value.plan.slots[index].kind is not (DetachedSlotKind.List or DetachedSlotKind.HashCollection)
                    || value.Slot(index) is not { } held
                    || (held is object?[] list
                        ? NeoGeneratedTypesSupport.HeldListOrigin(value, index, list)
                        : NeoGeneratedTypesSupport.HashCollectionOrigin(held)) is not { } origin
                    || ReadDetachedCollectionAlias(origin, ctx) is not { } stored
                    || FindRowReference(stored, ctx) is not { member: { } member } row)
                    continue;
                if (held is object?[] entries)
                {
                    SetRowReference(ctx, NeoGeneratedTypesSupport.ReleaseDetachedOrigin(ctx.client, origin, entries), row);
                    continue;
                }
                if (held is RuntimeSet set)
                    set.origin = null;
                else if (held is RuntimeDictionary map)
                    map.origin = null;
                BindInsertedCollection(held, member, row.valueId, row.ownership, ctx);
            }
        }

        private static NeoScriptObject? HostObject(object? value) => value switch
        {
            NeoScriptObject detached => detached,
            NeoGeneratedClassValue { PendingValue: NeoScriptObject pending } => pending,
            NeoObjectRecord record => record.attachedObject,
            _ => null,
        };

        internal static void MarkHostArgument(object? supplied, object? normalized, Context ctx)
        {
            if (HostObject(supplied) is { } original)
                original.hasHostReference = true;
            MarkHostArgumentValues(normalized, ctx);
        }

        private static void MarkHostArgumentValues(object? value, Context ctx)
        {
            if (HostObject(value) is { } detached)
                detached.hasHostReference = true;
            // A class or a stored collection is one host handle. Its owned
            // children do not become independent host references.
            if (value is NeoObjectRecord or NeoScriptObject
                || value is not (RuntimeTuple or object?[] or IDictionary<string, object?>)
                || ctx.TryRowReference(value, out _))
                return;
            if (value is RuntimeTuple tuple)
                foreach (object? entry in tuple)
                    MarkHostArgumentValues(entry, ctx);
            else if (value is object?[] entries)
                foreach (object? entry in entries)
                    MarkHostArgumentValues(entry, ctx);
            else if (value is IDictionary<string, object?> map)
                foreach (object? entry in map.Values)
                    MarkHostArgumentValues(entry, ctx);
        }

        /// <summary>
        /// A declared construction's evaluator value: a detached object when
        /// the class can live in slots, otherwise rows built eagerly. Replays
        /// and variant preparation always build rows.
        /// </summary>
        internal static object? ConstructDeclared(
            NeoGeneratedTypesSupport.NeoResolvedDeclaredConstructor resolved,
            object?[] argumentValues,
            IReadOnlyList<NeoGeneratedTypesSupport.RuntimeConstructorField> fields,
            Context ctx,
            Action<Context, int>? evaluateFieldValues,
            bool replayContext)
        {
            if (!replayContext
                && !ctx.client.IsReplayingVirtualInstance
                && !ctx.client.IsPreparingVariant
                && resolved.metadata.DetachedPlan(
                    ctx.client,
                    resolved.classTypeInfo.classId) is { } plan)
            {
                NeoScriptObject detached = NeoGeneratedTypesSupport.ConstructDetachedDeclared(
                    resolved,
                    plan,
                    argumentValues,
                    fields,
                    ctx,
                    evaluateFieldValues);
                return detached.attachedId is null ? detached : ForwardDetached(detached, ctx);
            }
            NeoGeneratedTypesSupport.RuntimeConstructedClassValue constructed =
                NeoGeneratedTypesSupport.ConstructDeclaredClassValueData(
                    resolved,
                    argumentValues,
                    fields,
                    ctx,
                    evaluateFieldValues);
            ctx.allocationTracker.RegisterSessionRoot(ctx.client, constructed.value.id);
            return TrackAndUnwrap(constructed.value, ctx, constructed.ownership, constructed.member);
        }

        /// <summary>
        /// The canonical record of <paramref name="value"/>'s row, so an
        /// object that had to materialize reads, writes and compares exactly
        /// like one built as rows.
        /// </summary>
        internal static object? ForwardDetached(NeoScriptObject value, Context ctx)
        {
            string id = AttachDetached(value, ctx);
            // A pending collection add may hold the row until the batch commits.
            ctx.client.NoteValueRead(id);
            NeoValueOwnership ownership = ctx.client.TryGetValueOwnership(id, out NeoValueOwnership stored)
                ? stored
                : NeoValueOwnership.Session;
            if (!ctx.client.TryGetValue(ownership, id, out MemberValue? row))
                throw new NSGetterRuntimeError($"Class value '{id}' is no longer stored.");
            object? record = TrackAndUnwrap(row!, ctx, ownership, value.plan.runtimePlan.factoryMember);
            // A shadow that moves the row onto a static leaf renames the object through its record.
            if (record is NeoObjectRecord { attachedObject: null } forwarded)
                forwarded.attachedObject = value;
            return record;
        }

        /// <summary>Whether <paramref name="value"/> became rows that have since been collected.</summary>
        internal static bool AttachedRowCollected(NeoScriptObject value, Context ctx)
        {
            if (value.attachedId is not string id)
                return false;
            ctx.client.NoteValueRead(id);
            NeoValueOwnership ownership = ctx.client.TryGetValueOwnership(id, out NeoValueOwnership stored)
                ? stored
                : NeoValueOwnership.Session;
            return !ctx.client.TryGetValue(ownership, id, out MemberValue? _);
        }

        /// <summary>A <see cref="KeyOf"/>'s slot index for one object plan and key.</summary>
        internal sealed class DetachedSlotSite
        {
            internal readonly DetachedClassPlan plan;
            internal readonly string key;
            internal readonly int index;
            /// <summary>The getter a class override reads the key through instead of its slot.</summary>
            internal readonly NSPropertyMember? getterOverride;
            internal readonly DetachedSlotSite? next;
            internal readonly int count;

            internal DetachedSlotSite(
                DetachedClassPlan plan,
                string key,
                int index,
                NSPropertyMember? getterOverride,
                DetachedSlotSite? next)
            {
                this.plan = plan;
                this.key = key;
                this.index = index;
                this.getterOverride = getterOverride;
                this.next = next;
                count = (next?.count ?? 0) + 1;
            }
        }

        /// <summary>
        /// <paramref name="key"/>'s slot in <paramref name="plan"/>, cached on
        /// <paramref name="site"/> so a hot read or write skips hashing the key.
        /// </summary>
        internal static bool TryFindDetachedSlot(
            DetachedClassPlan plan,
            string key,
            KeyOf? site,
            Context ctx,
            out int index)
        {
            if (site is null)
                return plan.slotByKey.TryGetValue(key, out index);
            DetachedSlotSite? slots = site.detachedSlots;
            for (DetachedSlotSite? slot = slots; slot is not null; slot = slot.next)
            {
                if (ReferenceEquals(slot.plan, plan) && SameId(slot.key, key))
                {
                    index = slot.index;
                    return true;
                }
            }
            if (!plan.slotByKey.TryGetValue(key, out index))
                return false;
            if ((slots?.count ?? 0) < CallSiteTarget.MaxTargets)
            {
                site.detachedSlots = new DetachedSlotSite(plan, key, index, DetachedGetterOverride(plan, key, ctx), slots);
                if (slots is null)
                    ctx.client.RememberSchemaResolutionSite(site);
            }
            return true;
        }

        /// <summary>The slot a site already resolved for <paramref name="plan"/> and the constant <paramref name="key"/>.</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static DetachedSlotSite? FindDetachedSlotSite(DetachedSlotSite? slots, DetachedClassPlan plan, object? key)
        {
            for (DetachedSlotSite? slot = slots; slot is not null; slot = slot.next)
            {
                if (ReferenceEquals(slot.plan, plan) && ReferenceEquals(slot.key, key))
                    return slot;
            }
            return null;
        }

        /// <summary>The getter a class override reads <paramref name="key"/> through, when it has one.</summary>
        private static NSPropertyMember? DetachedGetterOverride(DetachedClassPlan plan, string key, Context ctx)
        {
            var surface = plan.ClassNode(ctx.client).SurfaceMember(key);
            return surface?.member is { } stored && stored.id != surface.memberId
                ? NeoInterfaceDispatch.Of(ctx.client).ClassAccessor(plan.classId, surface.memberId, "get") as NSPropertyMember
                : null;
        }

        /// <summary>
        /// <see cref="TryReadDetachedMember"/> through a slot its site already
        /// resolved, so a repeat read hashes nothing.
        /// </summary>
        private static bool TryReadDetachedSite(
            NeoScriptObject value,
            DetachedSlotSite site,
            Context ctx,
            out object? result)
        {
            if (value.sharedGetterResult && ctx.client.TracksRowReads)
                value.NoteSharedRead();
            if (site.getterOverride is { } getterOverride)
            {
                result = DispatchNSGetterById(getterOverride.id, value, ctx, getterOverride);
                return true;
            }
            int index = site.index;
            if (value.State(index) != NeoScriptObject.DefaultSlot)
            {
                // A number, a boolean or an object is the slot's value as it stands.
                object? held = value.Slot(index);
                if (held is double or bool or NeoScriptObject)
                {
                    result = held;
                    return true;
                }
            }
            return TryReadDetachedSlot(value, index, ctx, out result);
        }

        /// <summary>
        /// Reads the stored member a dispatch already chose off a detached
        /// object, when <paramref name="key"/>'s slot holds that member.
        /// False leaves the read to the object's row.
        /// </summary>
        private static bool TryReadDetachedAccessor(
            NeoScriptObject value,
            string key,
            JsonMember accessor,
            Context ctx,
            out object? result)
        {
            result = null;
            if (!value.plan.slotByKey.TryGetValue(key, out int index))
                return false;
            JsonMember stored = value.plan.slots[index].member;
            if (!ReferenceEquals(stored, accessor) && !SameId(stored.id, accessor.id))
                return false;
            if (value.sharedGetterResult && ctx.client.TracksRowReads)
                value.NoteSharedRead();
            return TryReadDetachedSlot(value, index, ctx, out result);
        }

        /// <summary>
        /// Reads <paramref name="key"/> off a detached object: a stored slot,
        /// or an NSProperty getter bound to the object. False leaves every other key to the row path.
        /// </summary>
        internal static bool TryReadDetachedMember(
            NeoScriptObject value,
            string key,
            Context ctx,
            out object? result,
            KeyOf? site = null)
        {
            // Another getter reading a shared result's fields hears a later
            // write to them.
            if (value.sharedGetterResult && ctx.client.TracksRowReads)
                value.NoteSharedRead();
            if (DetachedGetterOverride(value.plan, key, ctx) is { } getterOverride)
            {
                result = DispatchNSGetterById(getterOverride.id, value, ctx, getterOverride);
                return true;
            }
            if (TryFindDetachedSlot(value.plan, key, site, ctx, out int index))
                return TryReadDetachedSlot(value, index, ctx, out result);
            result = null;
            MergedSchemaEntry? entry;
            try
            {
                entry = value.plan.ClassNode(ctx.client).SurfaceMember(key);
            }
            catch (CircularInheritanceError)
            {
                return false;
            }
            JsonMember? member = entry?.member;
            if (member is null)
                return false;
            if (entry!.member is NSPropertyMember { getter: not null })
            {
                result = DispatchNSGetterById(entry.memberId, value, ctx);
                return true;
            }
            return false;
        }

        /// <summary>
        /// C#'s read of a pending object's stored member: the slot's value, or
        /// a List slot's entries. False once it attached, and for a member
        /// only a row can answer; the generated view then reads its row.
        /// </summary>
        internal static bool TryReadDetachedView(NeoScriptObject value, string key, out object? result)
        {
            result = null;
            if (value.attachedId is not null || !value.plan.slotByKey.TryGetValue(key, out int index))
                return false;
            if (value.sharedGetterResult && value.client.TracksRowReads)
                value.NoteSharedRead();
            DetachedSlot slot = value.plan.slots[index];
            if (slot.kind == DetachedSlotKind.HashCollection)
                return false;
            if (slot.kind == DetachedSlotKind.Leaf && value.State(index) == NeoScriptObject.WrittenSlot)
            {
                // Generated views read bare option and lookup ids directly.
                result = value.Slot(index);
                return true;
            }
            if (value.State(index) == NeoScriptObject.WrittenSlot
                || slot.localizedDefault is null)
                return TryReadDetachedSlot(value, index, null, out result);
            // A localized default resolves its text on every read, as its
            // row's NeoMemberString.Text does, so a view held across a
            // locale change follows it.
            Context ctx = value.client.RentDirectFunctionContext(NeoValueOwnership.Session);
            try
            {
                result = ReadDefaultLeaf(value, slot, ctx);
                return true;
            }
            finally
            {
                value.client.ReturnDirectFunctionContext(ctx, null);
            }
        }

        /// <summary>
        /// C#'s read of a pending object's NSProperty: the getter runs with
        /// the temporary as <c>this</c>, as a NeoScript read of it would, so
        /// the read makes no rows.
        /// </summary>
        internal static NSGetterResult ComputeDetachedProperty(NeoScriptObject value, string key)
        {
            Context ctx = value.client.RentDirectFunctionContext(NeoValueOwnership.Session);
            object? result = null;
            try
            {
                MergedSchemaEntry? entry = value.plan.ClassNode(ctx.client).SurfaceMember(key);
                if (entry?.member is not NSPropertyMember { getter: not null } property)
                {
                    return NSGetterResult.Error(
                        "Compiled `getter` not yet available — save the code to compile it.");
                }
                result = ResolveHostCollection(DispatchNSGetterById(entry.memberId, value, ctx, property), ctx);
                return NSGetterResult.Ok(result);
            }
            catch (NSGetterRuntimeError ex)
            {
                return NSGetterResult.Error(ex.Message, NormalizeError(ex, ctx));
            }
            catch (Exception ex)
            {
                var failure = NormalizeError(ex, ctx);
                return NSGetterResult.Error(failure.Message, failure);
            }
            finally
            {
                value.client.ReturnDirectFunctionContext(ctx, result);
            }
        }

        private static bool TryReadDetachedSlot(
            NeoScriptObject value,
            int index,
            Context? ctx,
            out object? result)
        {
            DetachedSlot slot = value.plan.slots[index];
            if (value.State(index) == NeoScriptObject.DefaultSlot)
            {
                if (!TryReadSlotDefault(value, index, slot, ctx, out result))
                    return false;
            }
            else if (slot.kind == DetachedSlotKind.List)
                result = NeoGeneratedTypesSupport.DetachedArray(value, index);
            else if (slot.member is LookupMember)
                result = value.Slot(index);
            else
                result = NeoGeneratedTypesSupport.DetachedLeaf(value, index);

            // Generated views consume a bare id directly. Only an array
            // returned as-is can expose the slot's selection as an alias.
            if (slot.member is LookupMember lookup)
            {
                if (result is string id)
                {
                    if (ctx != null)
                        result = ReadSingleSelection(id, lookup, ctx, null);
                    return true;
                }
                if (ctx != null && result is object?[] ids)
                {
                    result = ReadLookupSelection(ids, lookup, ctx);
                    if (!ReferenceEquals(result, ids))
                        return true;
                }
            }
            result = NeoGeneratedTypesSupport.ExposeDetachedValue(value, index, result);
            return true;
        }

        private static bool TryReadSlotDefault(
            NeoScriptObject value,
            int index,
            DetachedSlot slot,
            Context? ctx,
            out object? result)
        {
            result = null;
            if (!slot.hasLiteralDefault)
                return false;
            switch (slot.kind)
            {
                case DetachedSlotKind.Class when slot.member is ClassMember { defaultValue: { value: not null, classId: { } id } }:
                    if (NeoGeneratedTypesSupport.ResolveDetachedClassPlan(value.client, id) is not { requiresConstructor: false, hasInitializers: false } child)
                        return false;
                    result = new NeoScriptObject(value.client, child, value.tracker)
                    {
                        owner = value,
                        sharedGetterResult = value.sharedGetterResult,
                    };
                    value.Slot(index) = result;
                    value.MarkInitialized(index);
                    return true;
                case DetachedSlotKind.HashCollection:
                    if (ctx is null)
                        return false;
                    var equality = new BoundEquality(slot.equalityType!, null, ctx);
                    result = slot.member is SetMember
                        ? KeepDerived(new RuntimeSet(new NeoHashTable<object?, object?>(equality, NeoHashTableKind.Set, 0), equality), slot.entryMember, true)
                        : KeepDerived(new RuntimeDictionary(equality), slot.entryMember, true);
                    value.Slot(index) = result;
                    break;
                case DetachedSlotKind.List:
                    // Fresh, never shared: the array's identity is its alias.
                    result = NeoGeneratedTypesSupport.SetDetachedArray(
                        value,
                        index,
                        NewCollectionEntries(0));
                    break;
                case DetachedSlotKind.Leaf:
                    result = ReadDefaultLeaf(value, slot, ctx!);
                    NeoGeneratedTypesSupport.SetDetachedLeaf(value, index, result);
                    break;
            }
            value.MarkDefaultRead(index);
            return true;
        }

        internal static object CopyScalarCollection(object source) => source switch
        {
            RuntimeSet { Table: { } table, Equality: { } equality } set => KeepDerived(
                new RuntimeSet(NeoHashTable<object?, object?>.CopySet(table, preserveHashes: true, comparer: equality), equality),
                DerivedEntryMember(set), true),
            RuntimeDictionary dict => KeepDerived(new RuntimeDictionary(dict.Equality,
                NeoHashTable<object?, object?>.CopyDictionary(dict.Table, dict.Equality, dict.Equality.KeyText, sameComparer: true)),
                DerivedEntryMember(dict), true),
            _ => throw new InvalidOperationException(),
        };

        /// <summary>
        /// A leaf member's literal default, read the way its default row reads.
        /// A number, bool, literal string or null is read once per slot.
        /// </summary>
        private static object? ReadDefaultLeaf(NeoScriptObject owner, DetachedSlot slot, Context ctx)
        {
            if (!ReferenceEquals(slot.sharedDefault, NeoGeneratedTypesSupport.UnreadDefault))
                return slot.sharedDefault;
            // Every object reads the slot's one default row instead of building its own.
            if (slot.localizedDefault is { } localized)
            {
                var member = (StringMember)slot.member;
                return member.textVariables == null
                    ? NeoMemberString.ResolveText(ctx.client, member, localized)
                    : NeoMemberString.ResolveText(ctx.client, member, localized, NeoTextOwner.OfThis(owner, ctx.valueOwnership, ctx));
            }
            object? value = CreateDefaultLeaf(owner, slot.member);
            if (value is null or double or bool or string)
                slot.sharedDefault = value;
            return value;
        }

        // A localized string default never reaches here: its slot keeps its row.
        private static object? CreateDefaultLeaf(NeoScriptObject owner, JsonMember member)
        {
            MemberValue? row = MemberValueFactory.CreateFromDefault(
                member,
                string.Empty,
                default,
                default);
            return row switch
            {
                NumberMemberValue number => number.BoxedValue,
                BoolMemberValue boolean => Box(boolean.value),
                StringMemberValue text => text.value,
                ArrayMemberValue { value: { Length: 1 } ids } when member is LookupMember && ids[0] != null => ids[0],
                ArrayMemberValue options => options.value is null ? null : ToObjectArray(options.value),
                Vector2MemberValue vector => OwnedLeaf(owner, vector.value),
                Vector3MemberValue vector => OwnedLeaf(owner, vector.value),
                ColorMemberValue color => OwnedLeaf(owner, color.value),
                _ => null,
            };
        }

        private static object? OwnedLeaf(NeoScriptObject owner, NeoVector2Value? value)
        {
            if (value is not null)
                value.detachedOwner = owner;
            return value;
        }

        private static object? OwnedLeaf(NeoScriptObject owner, NeoColorValue? value)
        {
            if (value is not null)
                value.detachedOwner = owner;
            return value;
        }

        /// <summary>
        /// The row of a vector or color read out of a detached object's slot
        /// or List slot: the owner materializes, the same member is read back
        /// through its row, and the slot's value becomes an alias of that row,
        /// so a field write through it lands where it would have had the
        /// object been built as rows.
        /// </summary>
        private static bool TryFindDetachedLeafRow(
            object leaf,
            NeoScriptObject owner,
            Context ctx,
            [NotNullWhen(true)] out RowReference? rowRef)
        {
            rowRef = null!;
            DetachedSlot[] slots = owner.plan.slots;
            int found = -1;
            int entry = -1;
            for (int index = 0; index < slots.Length && found < 0; index++)
            {
                if (slots[index].kind == DetachedSlotKind.Leaf)
                {
                    if (ReferenceEquals(owner.Slot(index), leaf))
                        found = index;
                    continue;
                }
                if (slots[index].kind != DetachedSlotKind.List
                    || NeoGeneratedTypesSupport.DetachedArray(owner, index) is not object?[] entries)
                {
                    continue;
                }
                entry = Array.IndexOf(entries, leaf);
                if (entry >= 0)
                    found = index;
            }
            if (found < 0)
                return false;
            object? read = DispatchedValue(DispatchSchemaMember(
                ForwardDetached(owner, ctx),
                slots[found].schemaKey,
                ctx));
            if (entry >= 0)
            {
                if (read is not object?[] ids || entry >= ids.Length)
                    return false;
                RowReference? listRef = FindRowReference(ids, ctx);
                read = ResolveValueIfId(
                    ids[entry],
                    ctx,
                    listRef?.ownership,
                    CollectionEntryMember(listRef, ids, ctx));
            }
            if (read is null || !ctx.TryRowReference(read, out rowRef))
                return false;
            SetRowReference(ctx, leaf, rowRef);
            return true;
        }

        /// <summary>
        /// Read the current collection through its original field.
        /// </summary>
        private static object? ReadDetachedCollectionAlias(
            NeoGeneratedTypesSupport.DetachedCollectionOrigin origin,
            Context ctx)
        {
            NeoScriptObject owner = origin.owner;
            if (owner.attachedId is null)
            {
                return NeoGeneratedTypesSupport.ExposeDetachedValue(
                    owner,
                    origin.index,
                    owner.plan.slots[origin.index].kind == DetachedSlotKind.HashCollection
                        ? owner.Slot(origin.index)
                        : NeoGeneratedTypesSupport.DetachedArray(owner, origin.index));
            }
            return DispatchedValue(DispatchSchemaMember(
                ForwardDetached(owner, ctx),
                owner.plan.slots[origin.index].schemaKey,
                ctx));
        }

        /// <summary>The list <paramref name="entries"/> stands for now, after code that may have changed it ran.</summary>
        internal static object? CurrentList(object?[] entries, Context ctx) =>
            RuntimeCollection(
                NeoGeneratedTypesSupport.TryGetDetachedCollectionOrigin(entries, out var origin)
                    ? ReadDetachedCollectionAlias(origin!, ctx)
                    : entries,
                ctx);

        /// <summary>
        /// Assigns a detached object's stored member when the value can stay
        /// detached. A local list, or another detached slot's list, takes the
        /// row path, which keeps it the same list (P127 §8.1).
        /// </summary>
        internal static bool TryWriteDetachedMember(
            NeoScriptObject value,
            string key,
            object? assigned,
            Context ctx,
            KeyOf? site) =>
            TryFindDetachedSlot(value.plan, key, site, ctx, out int index)
            // Only the constructor body's own collection arguments are copied.
            // Helpers, callbacks and setters keep their caller's local list.
            && (value.constructing && assigned is object?[] list
                && ctx.constructorArguments is { } arguments && Array.IndexOf(arguments, list) >= 0
                || !NeoGeneratedTypesSupport.AssignedLocalList(value.plan.slots[index], assigned, ctx)
                && !NeoGeneratedTypesSupport.HoldsOtherDetachedSlot(value, index, assigned))
            && NeoGeneratedTypesSupport.TryStoreDetachedSlot(value, index, assigned, ctx);

        /// <summary>
        /// The row collection a detached field stands for, its owner
        /// attached first. Any other value comes back as it is.
        /// </summary>
        internal static object? AttachDetachedCollection(object? value, Context ctx)
        {
            if (value is not (object?[] or RuntimeSet or RuntimeDictionary)
                || !NeoGeneratedTypesSupport.TryGetDetachedCollectionOrigin(value, out var origin))
                return value;
            NeoScriptObject owner = origin!.owner;
            return DispatchedValue(DispatchSchemaMember(
                ForwardDetached(owner, ctx),
                owner.plan.slots[origin.index].schemaKey,
                ctx));
        }
    }
}
