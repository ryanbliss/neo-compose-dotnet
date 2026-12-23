// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using UnityEngine;
using NeoCompose.Runtime.NeoScript;

namespace NeoCompose.Runtime
{
    public abstract class NeoGeneratedClassValue
        : NeoNode, IDisposable, INeoValuePayloadProvider, INeoValueReference, INeoWritableValueListener
    {
        /// <summary>
        /// The backing node. A view over a pending NeoScript temporary has
        /// none until something needs a row; reading this attaches it.
        /// </summary>
        protected NeoMemberClass node
        {
            get => nodeStore ?? AttachDetachedNode();
            private set => source = value;
        }
        // Attaching replaces the temporary or stored row with its bound node.
        private NeoMemberClass? nodeStore => source as NeoMemberClass;
        private object? source;
        private NeoScriptObject? detached => source as NeoScriptObject;
        private ObjectMemberValue? stored => source as ObjectMemberValue;
        private ClassMember? storedField;
        // The registry key a view claimed when its temporary's rows attached,
        // until its node takes it over. The view watches the root row as
        // long as it holds the key.
        private string? registeredMemberId;
        private readonly string fallbackClassId;
        private bool isDisposed;
        private bool pendingChild;
        private sealed class Subscriptions : List<IDisposable>
        {
            internal Action? Retarget;
            internal int GetterReaders;
            internal string? AnimationIdentity;
            internal object? FunctionHandler;
        }

        private Subscriptions? subscriptions;
        private NeoMemberClassWritable? writableNodeCache;
        // A view's member views, by key and view type. A class has few and
        // generated accessors read them by literal key, so a scan by
        // reference beats hashing the key and the type.
        private readonly struct StoredView
        {
            internal readonly string key;
            internal readonly Type type;
            internal readonly NeoMember? node;
            internal readonly object view;

            internal StoredView(string key, Type type, NeoMember? node, object view)
            {
                this.key = key;
                this.type = type;
                this.node = node;
                this.view = view;
            }
        }

        // Store entries together so each view does not need its own cache object.
        private StoredView[]? storedViews;
        private bool isClassDefaultReference;
        protected object? FunctionHandlerObject
        {
            get => subscriptions?.FunctionHandler;
            set
            {
                if (value != null || subscriptions != null)
                    (subscriptions ??= new()).FunctionHandler = value;
            }
        }
        protected NeoValueOwnership InheritedStorageOwnership
        {
            get; private set;
        }
        protected NeoMemberClassWritable writableNode =>
            writableNodeCache ??= NeoGeneratedTypesSupport.AsWritable(node, InheritedStorageOwnership);

        /// <summary>
        /// Resolves an exact internal-record relation declared from this
        /// wrapper's backing record. Unlike <see cref="valueId"/>, the source
        /// identity remains available to generated class-default wrappers.
        /// </summary>
        protected string? ResolveExactInternalRecordRelationTarget(
            string relationKind,
            string sourceRecordKind,
            string targetRecordKind)
        {
            string? sourceRecordId = node.value?.sourceValueId ?? node.overrideValueId ?? node.value?.id;
            if (string.IsNullOrWhiteSpace(sourceRecordId))
                return null;
            return client.InternalRecordRelations.ResolveExactTargetId(
                relationKind,
                sourceRecordKind,
                sourceRecordId!,
                targetRecordKind);
        }

        public string? valueId => isClassDefaultReference
            ? null
            : nodeStore is null
                ? (stored == null ? AttachDetachedRows() : StoredIdentity().id)
                : node.overrideValueId ?? node.value?.id;
        protected NeoPlacementOutcome TryPlaceLayerEntry(Vector2Int cell, INeoValueReference entry, bool tile)
        {
            if (entry is not NeoGeneratedClassValue generated)
                throw new ArgumentException("Placement requires a generated class value.", nameof(entry));
            return client.TryPlaceLayerEntry(this, cell, generated, tile);
        }

        public string? classId => nodeStore?.ClassId ?? (stored != null ? fallbackClassId : detached?.plan.classId);
        internal ClassMember BackingMember => node.member;
        public bool IsReadOnly
        {
            get;
        }
        internal NeoValueOwnership ValueOwnership => node.ownership;
        internal NeoMemberClass BackingNode => node;
        internal NeoMemberClass? BoundNode => nodeStore;
        internal NeoMemberClassWritable WritableBackingNode => writableNode;
        /// <summary>The store this view's calls write through, as <see cref="InvokeFunction(string, object?[])"/> uses.</summary>
        internal NeoValueOwnership StorageOwnership => InheritedStorageOwnership;
        internal string AnimationInstanceIdentity =>
            valueId ?? $"wrapper:{(subscriptions ??= new()).AnimationIdentity ??= System.Guid.NewGuid().ToString("N")}";

        internal void MarkClassDefaultReference()
        {
            isClassDefaultReference = true;
        }

        protected NeoGeneratedClassValue(
            NeoClient client,
            NeoMemberClass node,
            string fallbackClassId,
            bool isReadOnly = true,
            NeoValueOwnership inheritedStorageOwnership = NeoValueOwnership.Asset)
            : base(client)
        {
            this.node = node;
            this.fallbackClassId = fallbackClassId;
            IsReadOnly = isReadOnly;
            // A read-only generated interface is still a view of its backing
            // store. Its factory's default Asset argument must not redirect
            // computed members or methods away from a Save/Session receiver.
            InheritedStorageOwnership = inheritedStorageOwnership == NeoValueOwnership.Asset
                ? node.ownership : inheritedStorageOwnership;
            this.node.OnDisposed += DisposeHandler;
            LazyInitialize();
            // A view over a value no member holds (C# `new`, a clone) is the
            // row's identity: NeoScript calling back into the row must reach
            // this wrapper's FunctionHandler. Never evict an existing view.
            if (node.member.unplaced)
                client.ClaimGeneratedClassValue(this, node);
        }

        /// <summary>
        /// A Session view over a NeoScript temporary that has not become rows.
        /// Stored members read its slots through <see cref="TryReadDetached"/>;
        /// anything else attaches it.
        /// </summary>
        protected NeoGeneratedClassValue(NeoClient client, NeoDetachedValue value, bool isReadOnly)
            : base(client)
        {
            if (value.Row is { } row)
            {
                source = row;
                storedField = value.Field;
                if (this is NeoGeneratedWorldObjectValue world)
                    world.initialRevision = client.NodeRevision;
                IsReadOnly = isReadOnly;
                InheritedStorageOwnership = NeoValueOwnership.Save;
                fallbackClassId = NeoGeneratedTypesSupport.DetachedClassId(value);
                if (value.Key.memberId == null)
                {
                    // LazyInitialize may immediately read or materialize this child.
                    pendingChild = true;
                    row.inlineFields!.pendingView = this;
                }
                else
                {
                    RegisterStored(row, value.Key);
                }
                try
                {
                    LazyInitialize();
                }
                catch
                {
                    // Initialization may already have opened this view's row.
                    DisposeView();
                    throw;
                }
                return;
            }
            source = value.Temporary!;
            detached!.hasHostReference = true;
            fallbackClassId = detached.plan.classId;
            IsReadOnly = isReadOnly;
            InheritedStorageOwnership = NeoValueOwnership.Session;
            LazyInitialize();
        }

        /// <summary>
        /// Reads stored member <paramref name="key"/> of a pending temporary
        /// without making rows. False once attached, or for a member only a
        /// row can answer; the caller then reads <see cref="node"/>.
        /// </summary>
        protected internal bool TryReadDetached(string key, out object? value)
        {
            if (detached is null)
            {
                if (stored != null && !isDisposed)
                {
                    if (registeredMemberId != null)
                        return ReadStoredField(stored, key, out value);
                    if (client.CanReadPrivatePlacement && stored.inlineFields is { pendingSnapshot: { } snapshot } packed
                        && ReferenceEquals(packed.pendingView, this))
                    {
                        foreach (var field in snapshot.Fields)
                            if (field.key == key)
                                return ReadScalar(field.value, out value);
                    }
                }
                value = null;
                return false;
            }
            return NSGetterEvaluator.TryReadDetachedView(detached, key, out value);
        }

        /// <summary>The temporary this view reads until it builds its node; its rows may already be attached.</summary>
        internal NeoScriptObject? PendingValue => detached;

        /// <summary>
        /// Reads single-select lookup <paramref name="key"/> of a pending
        /// temporary without making rows: the selected entry, or null when
        /// unset. False once it attached; the caller then reads its row.
        /// </summary>
        protected bool TryReadDetachedLookup(string key, out NeoMember? selected)
        {
            selected = null;
            if (!TryReadDetached(key, out object? value))
                return false;
            if (NeoGeneratedTypesSupport.ReadSelectedId(value) is { } id)
            {
                var lookup = (LookupMember)detached!.plan.slots[detached.plan.slotByKey[key]].member;
                selected = NeoMemberLookup.ResolveSelected(client, lookup, id);
            }
            return true;
        }

        /// <summary>
        /// Computes NSProperty <paramref name="key"/> on this view's receiver.
        /// A pending temporary computes as itself, so the read makes no rows.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        protected NSGetterResult ComputeProperty(string key)
        {
            if (detached is { attachedId: null } pending)
                return NSGetterEvaluator.ComputeDetachedProperty(pending, key);
            return writableNode.Get<NeoMemberNSProperty>(key).Compute(valueId!);
        }

        // Generated calls pass their arguments positionally, so a call
        // allocates no argument array: the scope copies the arguments in.
        protected object? InvokeFunction(string key) => InvokeGenericFunction(key, null, Array.Empty<object?>());
        protected object? InvokeGenericFunction(string key, TypeInfo[] typeArguments) => InvokeGenericFunction(key, typeArguments, Array.Empty<object?>());

        protected object? InvokeFunction(string key, object? arg0) => InvokeGenericFunction(key, null, arg0);

        protected object? InvokeGenericFunction(string key, TypeInfo[]? typeArguments, object? arg0) =>
            InvokeBorrowed(key, typeArguments, NeoArgumentArrays.RentWith(arg0));

        protected object? InvokeFunction(string key, object? arg0, object? arg1) => InvokeGenericFunction(key, null, arg0, arg1);
        protected object? InvokeGenericFunction(string key, TypeInfo[]? typeArguments, object? arg0, object? arg1) =>
            InvokeBorrowed(key, typeArguments, NeoArgumentArrays.RentWith(arg0, arg1));

        protected object? InvokeFunction(string key, object? arg0, object? arg1, object? arg2) => InvokeGenericFunction(key, null, arg0, arg1, arg2);
        protected object? InvokeGenericFunction(string key, TypeInfo[]? typeArguments, object? arg0, object? arg1, object? arg2) =>
            InvokeBorrowed(key, typeArguments, NeoArgumentArrays.RentWith(arg0, arg1, arg2));

        protected object? InvokeFunction(string key, object? arg0, object? arg1, object? arg2, object? arg3) => InvokeGenericFunction(key, null, arg0, arg1, arg2, arg3);
        protected object? InvokeGenericFunction(string key, TypeInfo[]? typeArguments, object? arg0, object? arg1, object? arg2, object? arg3) =>
            InvokeBorrowed(key, typeArguments, NeoArgumentArrays.RentWith(arg0, arg1, arg2, arg3));

        private object? InvokeBorrowed(string key, TypeInfo[]? typeArguments, object?[] args)
        {
            try
            {
                return InvokeGenericFunction(key, typeArguments, args);
            }
            finally
            {
                NeoArgumentArrays.Return(args);
            }
        }

        /// <summary>
        /// Calls an immediate instance function <paramref name="key"/> on this
        /// view's receiver, using the loaded implementation. A pending
        /// temporary is called as itself, so the
        /// call makes no rows.
        /// </summary>
        protected object? InvokeFunction(string key, object?[] args) => InvokeGenericFunction(key, null, args);

        /// <summary>
        /// Calls immediate generic instance NSFunction <paramref name="key"/>
        /// with <paramref name="typeArguments"/>, as <see cref="InvokeFunction(string, object?[])"/> does.
        /// </summary>
        protected object? InvokeGenericFunction(string key, TypeInfo[]? typeArguments, object?[] args)
        {
            if (detached is { attachedId: null } pending)
                return NeoNSFunctionRuntime.InvokeDetached(pending, key, args, typeArguments);
            if (valueId is null)
            {
                throw new InvalidOperationException(
                    $"Cannot invoke NSFunction '{key}' without a backing receiver value id.");
            }
            // Resolve against the current schema. Dispatch still runs through
            // the loaded function body, including overrides on script subclasses.
            var owner = writableNode;
            if (owner.ClassId is { } classId && client.ResolveInstanceSurfaceMember(classId, key)?.member is NSFunctionMember method)
            {
                var id = valueId!;
                var held = owner.HeldValueNode(id);
                return NeoMemberNSFunction.Invoke(client, method, client.ChildValueOwnership(method, owner.ownership, null),
                    id, ref held, args, typeArguments);
            }
            return owner.Get<NeoMemberNSFunction>(key).Invoke(valueId!, args, typeArguments);
        }

        // Explicit implementations can be inherited system members or script overrides.
        protected object? InvokeSystemFunction(string key, TypeInfo[]? typeArguments) =>
            InvokeBorrowedSystemFunction(key, typeArguments, Array.Empty<object?>());

        protected object? InvokeSystemFunction(string key, TypeInfo[]? typeArguments, object? arg0) =>
            InvokeBorrowedSystemFunction(key, typeArguments, NeoArgumentArrays.RentWith(arg0));

        protected object? InvokeSystemFunction(string key, TypeInfo[]? typeArguments, object? arg0, object? arg1) =>
            InvokeBorrowedSystemFunction(key, typeArguments, NeoArgumentArrays.RentWith(arg0, arg1));

        protected object? InvokeSystemFunction(string key, TypeInfo[]? typeArguments, object? arg0, object? arg1, object? arg2) =>
            InvokeBorrowedSystemFunction(key, typeArguments, NeoArgumentArrays.RentWith(arg0, arg1, arg2));

        protected object? InvokeSystemFunction(string key, TypeInfo[]? typeArguments, object? arg0, object? arg1, object? arg2, object? arg3) =>
            InvokeBorrowedSystemFunction(key, typeArguments, NeoArgumentArrays.RentWith(arg0, arg1, arg2, arg3));

        /// <summary>Consumes a fresh argument array. The bridge normalizes its entries in place.</summary>
        protected object? InvokeSystemFunction(string key, TypeInfo[]? typeArguments, object?[] arguments) =>
            InvokeBorrowedSystemFunction(key, typeArguments, arguments);

        private object? InvokeBorrowedSystemFunction(string key, TypeInfo[]? typeArguments, object?[] args)
        {
            try
            {
                if (classId is { } owner
                    && client.ResolveInstanceSurfaceMember(owner, key)?.memberId is { } memberId
                    && memberId.StartsWith("system_", StringComparison.Ordinal)
                    && client.TryGetMember(memberId, out Member? declaration)
                    && declaration is FunctionMember function && declaration.kind == MemberKind.Function)
                    return NSGetterEvaluator.InvokeGeneratedSystemFunction(this, function, args, typeArguments);
                return InvokeGenericFunction(key, typeArguments, args);
            }
            finally
            {
                NeoArgumentArrays.Return(args);
            }
        }

        public override bool Equals(object? obj) =>
            (bool)NSGetterEvaluator.InvokeGeneratedObjectMember(this, ObjectMemberKind.Equals, obj)!;

        public override int GetHashCode() =>
            (int)NSGetterEvaluator.InvokeGeneratedObjectMember(this, ObjectMemberKind.GetHashCode, null)!;

        public override string? ToString() =>
            (string?)NSGetterEvaluator.InvokeGeneratedObjectMember(this, ObjectMemberKind.ToString, null);

        // Several nodes may share a registry key. Invalidate every cached alias
        // when this wrapper leaves the registry, including on a retarget.
        internal int RegistryGeneration;
        internal bool IsDisposed => isDisposed;

        /// <summary>
        /// Attaches the pending temporary's rows and claims the registry key
        /// its node will have, without building the node: an id is often all
        /// a caller needs, and a list add retargets the view to the entry's
        /// own node anyway.
        /// </summary>
        private void RegisterStored(ObjectMemberValue row, NeoNodeKey key)
        {
            registeredMemberId = key.memberId;
            client.RegisterGeneratedClassValue(this, key);
            client.AddWritableValueListener(row.id, this);
        }

        internal void BindStoredChild(ObjectMemberValue child)
        {
            pendingChild = false;
            source = child;
            RegisterStored(child, new NeoNodeKey(storedField!.RuntimeDeclarationIdentity, child.id, NeoValueOwnership.Save));
        }

        private ObjectMemberValue StoredIdentity()
        {
            if (!pendingChild)
                return stored!;
            if (isDisposed)
                throw new ObjectDisposedException(nameof(NeoGeneratedClassValue));
            if (stored?.inlineFields is { } fields && ReferenceEquals(fields.pendingView, this))
                client.MaterializePrivate(stored, fields.pendingKey);
            if (pendingChild)
                throw new InvalidOperationException("The containing placement has been removed.");
            return stored!;
        }

        private string AttachDetachedRows()
        {
            NeoScriptObject value = detached!;
            // An attached view keeps its id after disposal, as a node-backed one does.
            if (value.attachedId is string attached && (registeredMemberId is not null || isDisposed))
                return attached;
            if (isDisposed)
                throw new ObjectDisposedException(NeoDiagnostic.NameOf(this));
            string id = NSGetterEvaluator.AttachDetached(value, null);
            if (registeredMemberId is null)
            {
                var key = new NeoNodeKey(
                    NeoGeneratedTypesSupport.UnplacedClassMemberId(value.plan.classId),
                    id,
                    NeoValueOwnership.Session);
                registeredMemberId = key.memberId;
                client.RegisterGeneratedClassValue(this, key);
                client.AddWritableValueListener(id, this);
            }
            return id;
        }

        // A node disposes its view when its row is removed; a view without one watches the row itself.
        void INeoWritableValueListener.OnWritableValueChanged(NeoValueOwnership ownership, string changedValueId)
        {
            if (ownership == InheritedStorageOwnership
                && !client.TryGetOverlaidValue(ownership, changedValueId, out MemberValue? _))
            {
                Dispose();
            }
        }

        private void ReleaseAttachedRows()
        {
            if (registeredMemberId == null)
                return;
            string registeredRowId = stored?.id ?? detached!.attachedId!;
            client.RemoveWritableValueListener(registeredRowId, this);
            client.UnregisterGeneratedClassValue(this, new NeoNodeKey(registeredMemberId, registeredRowId, InheritedStorageOwnership));
            registeredMemberId = null;
        }

        private NeoMemberClass AttachDetachedNode()
        {
            if (stored != null)
            {
                if (isDisposed)
                    throw new ObjectDisposedException(NeoDiagnostic.NameOf(this));
                var row = StoredIdentity();
                var member = storedField ?? NeoGeneratedTypesSupport.ClassValueMember(client, row.id, row, row.classId!);
                client.RemoveWritableValueListener(row.id, this);
                registeredMemberId = null;
                var bound = (NeoMemberClassWritable)NeoMember.CreateWritable(client, member, row.id, NeoValueOwnership.Save, bindsOnRead: true);
                node = bound;
                storedField = null;
                if (this is NeoGeneratedWorldObjectValue world)
                {
                    if (world.initialPosition is { } position)
                        CacheStoredView("Position", bound.Get<NeoMemberVector3Writable>("Position"), position);
                    world.ClearInitialViews();
                }
                bound.OnDisposed += DisposeHandler;
                return bound;
            }
            NeoScriptObject value = detached!;
            string id = AttachDetachedRows();
            NeoMemberClass attached = NeoGeneratedTypesSupport.ClassValueNode(
                client,
                id,
                value.plan.classId,
                NeoValueOwnership.Session);
            ReleaseAttachedRows();
            node = attached;
            attached.OnDisposed += DisposeHandler;
            client.RegisterGeneratedClassValue(this, attached);
            return attached;
        }

        // Revalidate a private placement once after any row was replaced.
        // Observers always use the member node so they capture dependencies.
        private bool CurrentPlacement(ObjectMemberValue row, NeoGeneratedWorldObjectValue world)
        {
            if (isDisposed || pendingChild || !client.CanReadPrivatePlacement)
                return false;
            if (client.NodeRevision == world.initialRevision)
                return true;
            if (!client.saveValues.TryGetValue(row.id, out var current) || !ReferenceEquals(current, row))
                return false;
            world.initialRevision = client.NodeRevision;
            world.initialChild = null;
            return true;
        }

        private bool ReadStoredField(ObjectMemberValue row, string key, out object? value)
        {
            value = null;
            if (this is not NeoGeneratedWorldObjectValue world || !CurrentPlacement(row, world))
                return false;
            if (ReferenceEquals(world.initialChildKey, key) && world.initialChild is { IsDisposed: false } cached
                && cached.RegistryGeneration == world.initialChildGeneration)
            {
                value = cached;
                return true;
            }
            if (row.inlineFields is { } fields && fields.scalarKey == key)
            {
                value = fields.scalar;
                return true;
            }
            if (row.inlineFields is { pendingSnapshot: { } pending } packed && packed.pendingKey == key)
            {
                if (packed.pendingView is not { IsDisposed: false })
                {
                    var schema = NeoGeneratedTypesSupport.ResolveRuntimeClassPlan(client, row.classId!);
                    if (schema.membersBySchemaKey[key] is not ClassMember member)
                        return false;
                    value = client.OpenStoredChild(row, member, pending);
                }
                else
                    value = packed.pendingView;
                return value != null;
            }
            if (row.StoredFieldId(key, expand: false) is not string id || client.PendingScriptWrites?.Touches(id) == true
                || !client.saveValues.TryGetValue(id, out var field))
                return false;
            switch (field)
            {
                case ObjectMemberValue { inlineFields.clone: not null } nested:
                    var schema = NeoGeneratedTypesSupport.ResolveRuntimeClassPlan(client, row.classId!);
                    if (schema.membersBySchemaKey[key] is not ClassMember member
                        || client.OpenStoredView(nested, member) is not { } view)
                        return false;
                    value = world.initialChild = view;
                    world.initialChildKey = key;
                    world.initialChildGeneration = view.RegistryGeneration;
                    return true;
                default:
                    return ReadScalar(field, out value);
            }
        }

        private static bool ReadScalar(MemberValue field, out object? value)
        {
            value = field switch
            {
                NumberMemberValue number => number.BoxedValue,
                BoolMemberValue { value: bool flag } => NSGetterEvaluator.Box(flag),
                _ => null,
            };
            return value != null;
        }

        internal bool ReadInitialPosition(out Vector3 result)
        {
            if (stored is { inlineFields.Position: { } position } row
                && this is NeoGeneratedWorldObjectValue world && CurrentPlacement(row, world))
            {
                result = new Vector3((float)position.x, (float)position.y, (float)position.z);
                return true;
            }
            result = default;
            return false;
        }

        protected bool TryReadStoredPosition(bool guard, out NeoVector3 value)
        {
            if (stored is { } row && this is NeoGeneratedWorldObjectValue world
                && CurrentPlacement(row, world) && (world.initialPosition != null || row.inlineFields?.Position != null))
            {
                value = world.initialPosition ??= new NeoVector3(world, guard);
                return true;
            }
            value = null!;
            return false;
        }

        // Views read their current backing node; cache the wrapper, never its value.
        // Owner-local entries preserve the permission callbacks of writable views.
        protected bool TryGetStoredView<TView>(
            string key, NeoMember member, out TView view) where TView : class
        {
            if (FindStoredView(key, typeof(TView), member) is { } cached && !member.isDisposed)
            {
                view = (TView)cached;
                return true;
            }
            view = null!;
            return false;
        }

        protected TView CacheStoredView<TView>(
            string key, NeoMember member, TView view) where TView : class
        {
            StoreView(key, typeof(TView), member, view);
            return view;
        }

        private object? FindStoredView(string key, Type type, NeoMember? member)
        {
            if (storedViews is not { } entries)
                return null;
            foreach (ref readonly var entry in entries.AsSpan())
            {
                if (ReferenceEquals(entry.node, member) && ReferenceEquals(entry.type, type) && entry.key == key)
                    return entry.view;
            }
            return null;
        }

        private void StoreView(string key, Type type, NeoMember? member, object view)
        {
            var entries = storedViews ??= new StoredView[1];
            int index = 0;
            while (index < entries.Length && entries[index].key is not null
                && !(ReferenceEquals(entries[index].type, type) && entries[index].key == key))
                index++;
            if (index == entries.Length)
            {
                Array.Resize(ref entries, entries.Length * 2);
                storedViews = entries;
            }
            entries[index] = new StoredView(key, type, member, view);
        }

        /// <summary>A pending view's List member, reading its slot until the owner attaches.</summary>
        protected NeoList<T> DetachedList<T>(
            string key,
            Func<object?, T> readEntry,
            Func<NeoClient, NeoMember, T> createItem,
            Func<T, NeoValueWritePayload?> serializeItem,
            Action? beforeWrite = null,
            Func<bool>? isReadOnly = null)
        {
            return CacheDetachedView(key, new NeoList<T>(
                client,
                this,
                key,
                readEntry,
                createItem,
                serializeItem,
                beforeWrite,
                isReadOnly));
        }

        /// <inheritdoc cref="DetachedList{T}"/>
        protected NeoReadOnlyList<T> DetachedReadOnlyList<T>(
            string key,
            Func<object?, T> readEntry,
            Func<NeoClient, NeoMember, T> createItem)
        {
            return CacheDetachedView(key, new NeoReadOnlyList<T>(client, this, key, readEntry, createItem));
        }

        /// <summary>The cached view a <see cref="DetachedList{T}"/> call made, checked first so a repeat read allocates nothing.</summary>
        protected bool TryGetDetachedView<TView>(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TView? view)
            where TView : class
        {
            if (FindStoredView(key, typeof(TView), null) is { } cached)
            {
                view = (TView)cached;
                return true;
            }
            view = null;
            return false;
        }

        private TView CacheDetachedView<TView>(string key, TView view) where TView : class
        {
            StoreView(key, typeof(TView), null, view);
            return view;
        }

        protected void ThrowIfReadOnly(string memberName)
        {
            if (!IsReadOnly)
                return;
            throw new InvalidOperationException(
                $"Cannot write generated Neo member '{memberName}' because this {NeoDiagnostic.NameOf(this)} value is read-only.");
        }

        public bool TryWritable<TWritable>(out TWritable writable)
            where TWritable : class, INeoValueReference
        {
            if (!IsReadOnly && this is TWritable match)
            {
                writable = match;
                return true;
            }

            writable = null!;
            return false;
        }

        /// <summary>
        /// P112 §8. A reference to this value's <paramref name="field"/>, as
        /// NeoScript's <c>Reference(value.Field)</c> forms it.
        /// </summary>
        public NeoReference<T> ReferenceTo<T>(NeoField<T> field)
        {
            if (field is null)
                throw new ArgumentNullException(nameof(field));
            return new NeoReference<T>(client, this, field.Key, NeoScriptExecutor.ReferenceTargetId(client, this, field.Key));
        }

        public virtual void Dispose() => DisposeView();

        private void DisposeView()
        {
            if (isDisposed)
                return;
            isDisposed = true;
            storedViews = null;
            // A pending view has no node, and disposing it must not make rows.
            if (nodeStore is null)
            {
                if (pendingChild && stored?.inlineFields is { } fields && ReferenceEquals(fields.pendingView, this))
                    fields.pendingView = null;
                ReleaseAttachedRows();
                return;
            }
            if (OwnsBackingValueLifetime)
                client.ReleaseAnimationClips(this);
            if (subscriptions is not null)
            {
                foreach (var subscription in subscriptions.ToArray())
                {
                    subscription.Dispose();
                }
                subscriptions.Clear();
            }
            node.OnDisposed -= DisposeHandler;
            if (writableNodeCache is not null && !ReferenceEquals(writableNodeCache, node))
            {
                writableNodeCache.Dispose();
            }
            writableNodeCache = null;
            client.UnregisterGeneratedClassValue(this, node);
        }

        internal void RetargetWritableReference(
            ClassMember member,
            string valueId,
            NeoValueOwnership ownership)
        {
            if (IsReadOnly)
                return;
            if (ownership == NeoValueOwnership.Asset)
                return;
            // An attached view that never built its node retargets without one.
            NeoMemberClass? previous = nodeStore;
            if (previous is not null
                && previous.member.id == member.id
                && previous.overrideValueId == valueId
                && previous.ownership == ownership)
            {
                InheritedStorageOwnership = ownership;
                return;
            }

            // Moving a lazy view to a different store must not open its
            // entire subtree. Subscriptions rebind the fields they need.
            var next = NeoMember.CreateWritable(
                client,
                member,
                valueId,
                ownership,
                bindsOnRead: previous?.BindsOnRead ?? true) as NeoMemberClassWritable;
            if (next is null)
            {
                throw new InvalidOperationException(
                    $"Cannot retarget generated value '{NeoDiagnostic.NameOf(this)}' to non-class member '{member.id}'.");
            }

            storedViews = null;
            if (previous is not null)
            {
                previous.OnDisposed -= DisposeHandler;
                if (subscriptions is { GetterReaders: > 0 })
                    previous.PrepareChanged -= PrepareGetter;
                client.UnregisterGeneratedClassValue(this, previous);
            }
            else
            {
                ReleaseAttachedRows();
            }
            source = null;
            storedField = null;
            if (this is NeoGeneratedWorldObjectValue world)
                world.ClearInitialViews();
            if (writableNodeCache is not null && !ReferenceEquals(writableNodeCache, previous))
            {
                writableNodeCache.Dispose();
            }

            node = next;
            InheritedStorageOwnership = ownership;
            writableNodeCache = next;
            node.OnDisposed += DisposeHandler;
            client.RegisterGeneratedClassValue(this, node);
            if (subscriptions is { GetterReaders: > 0 })
                node.PrepareChanged += PrepareGetter;
            subscriptions?.Retarget?.Invoke();

            if (previous is not null && !ReferenceEquals(previous, next))
            {
                previous.Dispose();
            }
        }

        /// <summary>
        /// Optionally use to lazy initialize class data.
        /// Useful for non-generated partial class members to do their own initialization even when internal constructor is used.
        /// </summary>
        protected virtual void LazyInitialize()
        {
            // Do nothing by default
        }

        /// <summary>
        /// Whether disposing this wrapper should release everything keyed to
        /// the BACKING VALUE — currently the compiled animation clips, which
        /// <see cref="NeoClient.ReleaseAnimationClips"/> drops by value
        /// identity, not by wrapper identity.
        ///
        /// <para>True for every generated class: a generated wrapper is the
        /// value's representative, so its disposal is the value going away.
        /// A short-lived wrapper minted over a value someone else owns must
        /// override this to false, or disposing it would stop the real owner's
        /// running animations and throw away definitions it is still using
        /// (P67 §7.2's variant-application adapter is the case in point).</para>
        /// </summary>
        protected virtual bool OwnsBackingValueLifetime => true;

#if UNITY_EDITOR
        public virtual void OnDidSynchronize()
        {
            // Do nothing by default
        }

#endif

        NeoValuePayload INeoValuePayloadProvider.ToNeoValuePayload()
        {
            return NeoGeneratedTypesSupport.ValuePayload(node, fallbackClassId);
        }

        // The node's disposal listener keeps this wrapper alive as the single
        // owner of child subscriptions, which generated OnChanged methods
        // register. A change listener would make every node it wraps watched.
        private Action<NeoMember>? disposeHandler;
        private Action<NeoMember> DisposeHandler => disposeHandler ??= HandleNodeDisposed;

        private void HandleNodeDisposed(NeoMember disposed)
        {
            Dispose();
        }

        internal IDisposable WatchAnyChange(
            Action<NeoGeneratedClassValue, NeoMember, NeoChangeSource> handler)
        {
            if (handler is null)
                throw new ArgumentNullException(nameof(handler));
            return TrackRetargetableSubscription(() =>
            {
                NeoMemberClass watchedNode = node;
                void Handle(NeoMember changed)
                {
                    handler(this, changed, client.CurrentChangeSource);
                }
                watchedNode.OnChanged += Handle;
                // A handler that hears every change reads what it needs itself,
                // which records the reads its getters will be heard by.
                IDisposable? getters = WatchGetters();
                return new NeoDisposableSubscription(() =>
                {
                    watchedNode.OnChanged -= Handle;
                    getters?.Dispose();
                });
            });
        }

        protected string? LocalizedFieldId<T>(NeoField<T> field) =>
            field.Localized ? node.Get<NeoMemberString>(field.Key).TextId : null;

        protected IDisposable WatchField<T>(
            NeoField<T> field,
            Action<T, NeoChangeSource> handler,
            Func<T>? readValue = null)
        {
            if (handler is null)
                throw new ArgumentNullException(nameof(handler));
            if (readValue is null && field.Read is null)
                throw new ArgumentException("Supply a reader for a handwritten field.", nameof(field));
            if (typeof(NeoReference).IsAssignableFrom(typeof(T)))
                return WatchReferenceField(field, handler, readValue);
            return TrackRetargetableSubscription(() =>
            {
                NeoMemberClass watchedNode = node;
                void Handle(NeoMember changed)
                {
                    if (node.HoldsChildAt(field.Key, changed) && CanReadChange())
                    {
                        handler(readValue is null ? field.Read!(this) : readValue(), client.CurrentChangeSource);
                    }
                }
#if ENABLE_MONO
                // Prepare the typed callback when it is bound, without reading or
                // invoking user code. Mono otherwise JITs its generic trampoline
                // on the first gameplay notification (about 18 ms in Neowyn).
                Action<NeoMember> callback = Handle;
                _ = callback.Method.MethodHandle.GetFunctionPointer();
#endif
                watchedNode.OnChanged += Handle;
                IDisposable? getters = WatchGetters(field.KeyList);
                if (getters is not null)
                    ReadGetter(field.Key);
                return new NeoDisposableSubscription(() =>
                {
                    watchedNode.OnChanged -= Handle;
                    getters?.Dispose();
                });
            }, readsGetters: true);
        }

        private IDisposable WatchReferenceField<T>(
            NeoField<T> field, Action<T, NeoChangeSource> handler, Func<T>? readValue)
        {
            return TrackRetargetableSubscription(() =>
            {
                NeoMemberClass watchedNode = node;
                bool disposed = false;
                string? targetId = null;
                IDisposable? target = null;
                IDisposable? getters = null;
                Action deliver = null!;
                deliver = Deliver;

                T ReadAndFollowTarget()
                {
                    T value = readValue is null ? field.Read!(this) : readValue();
                    string? nextId = (value as NeoReference)?.TargetId;
                    if (nextId != targetId)
                    {
                        target?.Dispose();
                        targetId = nextId;
                        target = nextId is null ? null : client.SubscribeWritableValue(nextId, TargetChanged);
                    }
                    return value;
                }

                void Deliver()
                {
                    if (!disposed && CanReadChange())
                        handler(ReadAndFollowTarget(), client.CurrentChangeSource);
                }

                void TargetChanged(NeoValueOwnership ownership, string id)
                {
                    if (!disposed && id == targetId)
                        client.QueueFieldChange(deliver);
                }

                void Handle(NeoMember changed)
                {
                    if (disposed || !CanReadChange())
                        return;
                    bool fieldChanged = node.HoldsChildAt(field.Key, changed);
                    if (!fieldChanged && !ReferenceEquals(node, changed))
                        return;
                    // A new binding publishes the owner row before its specific
                    // child notification. Maintain the target during that first phase.
                    ReadAndFollowTarget();
                    if (fieldChanged)
                        client.QueueFieldChange(deliver);
                }

                void Unsubscribe()
                {
                    disposed = true;
                    watchedNode.PrepareChanged -= Handle;
                    target?.Dispose();
                    getters?.Dispose();
                }

                watchedNode.PrepareChanged += Handle;
                try
                {
                    getters = WatchGetters();
                    if (getters is not null)
                        ReadGetter(field.Key);
                    ReadAndFollowTarget();
                    return new NeoDisposableSubscription(Unsubscribe);
                }
                catch
                {
                    Unsubscribe();
                    throw;
                }
            });
        }

        protected IDisposable WatchChanges<TFields>(
            NeoFieldSet fields,
            Action<NeoChangedArgs<TFields>> handler)
        {
            if (handler is null)
                throw new ArgumentNullException(nameof(handler));
            var readersByKey = fields.ByKey;
            return TrackRetargetableSubscription(() =>
            {
                NeoMemberClass watchedNode = node;
                void Handle(NeoMember changed)
                {
                    if (!CanReadChange())
                        return;
                    if (node.TryGetSchemaKeyForChild(changed, out string? key)
                        && readersByKey.TryGetValue(key, out var reader))
                    {
                        handler(new NeoChangedArgs<TFields>(reader, reader.ReadBoxed(this), client.CurrentChangeSource));
                        return;
                    }
                    var changes = new Dictionary<INeoField, object?>();
                    if (key is null)
                        foreach (var field in fields.Ordered)
                            changes[field] = field.ReadBoxed(this);
                    handler(new NeoChangedArgs<TFields>(changes, client.CurrentChangeSource));
                }
                watchedNode.OnChanged += Handle;
                IDisposable? getters = WatchGetters(fields.Keys, allFields: true);
                if (getters is not null)
                    foreach (var field in fields.Ordered)
                        ReadGetter(field.Key);
                return new NeoDisposableSubscription(() =>
                {
                    watchedNode.OnChanged -= Handle;
                    getters?.Dispose();
                });
            }, readsGetters: true);
        }

        /// <summary>
        /// Raises this view's node when a getter on its row loses its
        /// memoized result because something it read changed. A getter is
        /// heard once per read, so each handler reads it again.
        /// </summary>
        // readKeys names the getters the handler re-reads; null is a handler
        // that hears every change without reading.
        private IDisposable? WatchGetters(IReadOnlyList<string>? readKeys = null, bool allFields = false) =>
            isClassDefaultReference || valueId is not string id
                ? null
                : client.WatchGetters(id, node, readKeys, allFields);

        /// <summary>Reads getter or templated text <paramref name="key"/>, if it is one, so its reads are recorded.</summary>
        private void ReadGetter(string key)
        {
            if (!node.TryGet<NeoMemberNSProperty>(key, out _))
            {
                if (node.TryGet<NeoMemberString>(key, out var text))
                    text.ReadForWatch();
                return;
            }
            // Spawn hooks can subscribe while a NeoScript batch commits. Its
            // reads cannot enter the memo, so arm the watch at the existing
            // field-delivery boundary after the batch has settled.
            if (!client.CanMemoizeGetters)
            {
                client.QueueFieldChange(() =>
                {
                    if (CanReadChange())
                        _ = ComputeProperty(key);
                });
            }
            else
                _ = ComputeProperty(key);
        }

        private bool CanReadChange()
        {
            // Grid dependencies publish after row removal but before every
            // view/listener has been retired. Never evaluate a dead receiver.
            return !isDisposed && (node.overrideValueId is not string id
                || client.TryGetValue(node.ownership, id, out MemberValue? _));
        }

        // Re-arm a computed field once before any user handler can write or
        // throw. Each handler still reads the live value when its turn comes.
        private void PrepareGetter(NeoMember changed)
        {
            if (changed is NeoMemberNSProperty or NeoMemberString { member: { textVariables: not null } }
                && node.TryGetSchemaKeyForChild(changed, out var key)
                && client.RereadsGetter(node, key)
                && CanReadChange())
                ReadGetter(key);
        }

        private IDisposable TrackRetargetableSubscription(Func<IDisposable> subscribe, bool readsGetters = false)
        {
            IDisposable current = subscribe();
            var listeners = subscriptions ??= new();
            if (readsGetters && ++listeners.GetterReaders == 1)
                node.PrepareChanged += PrepareGetter;
            void Rebind()
            {
                current.Dispose();
                current = subscribe();
            }
            listeners.Retarget += Rebind;
            return TrackSubscription(new NeoDisposableSubscription(() =>
            {
                listeners.Retarget -= Rebind;
                if (readsGetters && --listeners.GetterReaders == 0)
                    node.PrepareChanged -= PrepareGetter;
                current.Dispose();
            }));
        }

        private IDisposable TrackSubscription(IDisposable subscription)
        {
            var tracked = subscriptions ??= new();
            tracked.Add(subscription);
            return new NeoDisposableSubscription(() =>
            {
                subscription.Dispose();
                tracked.Remove(subscription);
            });
        }
    }
}
