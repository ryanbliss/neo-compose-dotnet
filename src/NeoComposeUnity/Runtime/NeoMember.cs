// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    /// <summary>
    /// Non-generic polymorphic root for the NeoMember hierarchy.
    /// Lets heterogeneous containers (e.g., Class / Dictionary
    /// child maps, List child arrays) hold any
    /// <see cref="NeoMember{TMember, TValue}"/> instance under
    /// one element type. Consumers iterating a non-generic
    /// <c>NeoMember</c> reference reach the typed view via
    /// pattern-matching:
    /// <code>
    /// if (child is NeoMemberString s) { /* s.member is StringMember */ }
    /// </code>
    ///
    /// <para>The two properties (<c>member</c>, <c>value</c>) are
    /// concrete here and shadowed (via <c>new</c>) on the typed
    /// <see cref="NeoMember{TMember, TValue}"/> intermediate so
    /// pattern-matched references reach a strongly-typed accessor
    /// without an extra cast. (Shadowing rather than covariant
    /// returns because the netstandard2.1 / Mono target Unity uses
    /// doesn't support runtime covariance.)</para>
    /// </summary>
    public abstract class NeoMember : NeoNode, System.IDisposable
    {
        internal virtual void RefreshCommittedValue()
        {
        }
        public Member member
        {
            get;
        }
        public NeoValueOwnership ownership
        {
            get;
        }
        /// <summary>
        /// The override-value-id passed to the ctor — together with
        /// <see cref="Member.id"/> it composes the registry key
        /// (<see cref="NeoNodeKey"/>). Lifted to the base so
        /// <see cref="Dispose"/> can compute the unregister key without
        /// reaching into the typed intermediate.
        /// </summary>
        public string? overrideValueId
        {
            get;
        }
        internal NeoNodeKey RegistryKey => new(member.RuntimeDeclarationIdentity, overrideValueId, ownership);
        private MemberValue? boundValue;

        /// <summary>
        /// Commits pending set removals and NeoScript writes before C# reads
        /// or writes through this node, which holds only the committed row.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal void ObserveScriptWrites()
        {
            client.SetRemovals?.Observe(boundValue?.id);
            if (boundValue is { } row && client.HasPendingScriptWrites)
                client.ObserveScriptWrites(row.id, HeldValueNode(row.id));
        }

        /// <summary>The committed row this node holds, without settling a pending write.</summary>
        internal MemberValue? CommittedRow => boundValue;

        internal int? PendingSetCount => client.SetRemovals?.CountFor(ownership, boundValue?.id);
        // The value node the typed value read last resolved.
        private protected NeoValueNode? valueNode;

        /// <summary>The live value node this member last read for <paramref name="id"/>, if it holds one.</summary>
        internal NeoValueNode? HeldValueNode(string id) =>
            valueNode is { live: true } node && node.id == id ? node : null;

        internal NeoValueNode? ResolveValueNode(string id) =>
            HeldValueNode(id) ?? (valueNode = client.ValueNode(id));

        // One id per member, so a rowless member's default read allocates none.
        private static readonly Dictionary<string, string> defaultValueIds = new(System.StringComparer.Ordinal);

        private protected static string DefaultValueId(string memberId)
        {
            if (!defaultValueIds.TryGetValue(memberId, out string? id))
                defaultValueIds[memberId] = id = $"__neo_default:{memberId}";
            return id;
        }

        internal bool IsRegisteredWithClient
        {
            get; set;
        }
        public MemberValue? value
        {
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            get
            {
                if (!client.ReadsUnobserved)
                    return ReadObservedValue();
                return boundValue;
            }
            protected set
            {
                client.UpdateNodeValueIndex(this, boundValue?.id, value?.id);
                boundValue = value;
            }
        }
        // A native comparer can read a held field without going through row resolution.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private MemberValue? ReadObservedValue()
        {
            ObserveScriptWrites();
            if (boundValue is { } row)
                client.HeldMemberReads?.Add(row.id);
            return boundValue;
        }

        /// <summary>
        /// The P42 <c>~partial</c> structured-leaf row bound to this node, or
        /// null (the overwhelmingly common case).
        ///
        /// <para><see cref="Create"/> picks the node CLR type from the member
        /// <b>declaration</b> kind, and
        /// <see cref="NeoMember{TMember, TValue}.value"/> is typed to the
        /// whole-value row for that kind — so a
        /// <see cref="PartialLeafMemberValue"/> written under a
        /// <c>Sprite</c> / vector / colour key inside an animation override
        /// graph can never surface through <see cref="value"/>. It resolves
        /// as null there, and the row would simply vanish. This untyped
        /// accessor is how it stays reachable: no cast is involved, so no
        /// cast can fail.</para>
        ///
        /// <para>Kept in sync with <see cref="value"/> — the two are never
        /// both non-null. The animation compiler reads the
        /// written field set from
        /// <c>partialLeafValue.value</c> (a
        /// <see cref="NeoPartialLeafValue"/>); nothing else should need it.
        /// </para>
        /// </summary>
        public PartialLeafMemberValue? partialLeafValue
        {
            get; protected set;
        }

        /// <summary>
        /// True when this node's bound row is a P42 <c>~partial</c> envelope
        /// rather than a whole value.
        /// </summary>
        public bool hasPartialLeafValue => partialLeafValue is not null;
        /// <summary>
        /// Parent <see cref="NeoMember"/> in the wrapper tree, or
        /// null at the root. Set by collection classes
        /// (<see cref="NeoMemberClass"/> /
        /// <see cref="NeoMemberDictionary"/> /
        /// <see cref="NeoMemberList"/>) when they construct child
        /// nodes; consumers (notably
        /// <see cref="NeoMemberNSProperty.Compute"/>) walk this chain
        /// to resolve <c>__this__</c> from the nearest Class-shaped
        /// ancestor.
        /// </summary>
        public NeoMember? parent
        {
            get; internal set;
        }
        private System.Action<NeoMember>? onChanged;

        public event System.Action<NeoMember>? OnChanged
        {
            add
            {
                bool first = onChanged is null;
                onChanged += value;
                WatchSubtree();
                if (first && onChanged is not null)
                    OnListened(true);
            }
            remove
            {
                onChanged -= value;
                if (onChanged is null)
                    OnListened(false);
            }
        }

        /// <summary>Hears <see cref="OnChanged"/> gain its first handler or lose its last.</summary>
        private protected virtual void OnListened(bool listened)
        {
        }

        private System.Action<NeoMember>? prepareChanged;

        // Internal subscription maintenance runs before user notifications.
        // A user callback may throw, but cannot leave a reference on its old target.
        internal event System.Action<NeoMember> PrepareChanged
        {
            add
            {
                prepareChanged += value;
                WatchSubtree();
            }
            remove => prepareChanged -= value;
        }

        internal void PrepareChange(NeoMember changed) => prepareChanged?.Invoke(changed);

        public event System.Action<NeoMember>? OnDisposed;

        private protected bool SubtreeWatched
        {
            get; private set;
        }

        // Changes bubble through holders. Bind existing children once and
        // propagate the watch to entries added later through Hold.
        internal void WatchSubtree()
        {
            if (SubtreeWatched)
                return;
            SubtreeWatched = true;
            try
            {
                OnWatched();
            }
            catch
            {
                SubtreeWatched = false;
                throw;
            }
        }

        private protected virtual void OnWatched()
        {
        }
        /// <summary>
        /// True after <see cref="Dispose"/> has run. Subclasses must
        /// short-circuit further work (events, setter mutations) when
        /// disposed; consumers holding stale references shouldn't expect
        /// further updates.
        /// </summary>
        public bool isDisposed
        {
            get; private set;
        }
        private bool isDisposingChildren;
        protected bool BeginDisposeChildren()
        {
            if (isDisposed || isDisposingChildren)
                return false;
            isDisposingChildren = true;
            return true;
        }
        // The containers holding this node, which hear its changes inside the
        // write that made them, while OnChanged listeners hear a commit once,
        // after it (NeoClient.RaiseChanged). The registry shares a node by key,
        // so every instance of a class holds the same declaration-backed or
        // value-less (Function, computed property) node. Holds are counted
        // rather than subscribed: a multicast delegate copies its whole
        // invocation list per add and remove, which made each holder cost
        // O(holders). One holder, the usual case, needs no map.
        private NeoMember? soleHolder;
        private Dictionary<NeoMember, int>? holders;

        protected NeoMember(
            NeoClient client,
            Member member,
            string? overrideValueId,
            NeoValueOwnership ownership = NeoValueOwnership.Asset) : base(client)
        {
            this.member = member;
            this.overrideValueId = overrideValueId;
            this.ownership = ownership;
            // Storage partitions (spec §6): binding a node to a world grid's
            // value id IS content access — lazily merge the grid's
            // `world:<gridClassId>` placement partition before subclasses
            // resolve the row. The bound row (the grid root, in main) yields
            // the type id the key is derived from; a no-op for non-grid value
            // ids (their type id keys no shipped partition) and for deep
            // placement ids that resolve no row until their partition loads.
            string? boundValueId = overrideValueId ?? member.valueId;
            if (boundValueId is not null)
            {
                client.EnsureWorldPartitionLoaded(boundValueId);
            }
        }

        /// <summary>
        /// Releases this node from the client's flat registry and marks
        /// it disposed. Idempotent. Subclasses override to release
        /// additional state (event subscriptions on the typed
        /// intermediate; child <see cref="NeoMember"/>s on
        /// collection classes) — they should still call
        /// <c>base.Dispose()</c> last so this method's bookkeeping
        /// runs after their cleanup.
        /// </summary>
        public virtual void Dispose()
        {
            if (isDisposed)
                return;
            isDisposed = true;
            OnDisposed?.Invoke(this);
            client.UnregisterNode(this);
        }

        internal void Hold(NeoMember holder)
        {
            if (holder.SubtreeWatched)
                WatchSubtree();
            if (soleHolder is null && holders is null)
            {
                soleHolder = holder;
                return;
            }
            if (holders is null)
            {
                holders = new Dictionary<NeoMember, int> { [soleHolder!] = 1 };
                soleHolder = null;
            }
            holders.TryGetValue(holder, out int count);
            holders[holder] = count + 1;
        }

        /// <summary>Drops one of <paramref name="holder"/>'s holds, and disposes this node once nothing holds it.</summary>
        internal void Release(NeoMember holder)
        {
            if (holders is null)
            {
                if (soleHolder is not null && soleHolder != holder)
                    return;
                soleHolder = null;
            }
            else
            {
                if (holders.TryGetValue(holder, out int count))
                {
                    if (count > 1)
                    {
                        holders[holder] = count - 1;
                        return;
                    }
                    holders.Remove(holder);
                }
                if (holders.Count != 0)
                    return;
            }
            Dispose();
        }

        /// <summary>Hears a change bubbled by a node this one holds.</summary>
        /// <param name="changed">The node the change started at.</param>
        /// <param name="child">The held node that passed it on.</param>
        protected internal virtual void HandleChildChanged(NeoMember changed, NeoMember child)
        {
        }

        protected void NotifyChanged()
        {
            NotifyChanged(this);
        }

        protected void NotifyChanged(NeoMember changed)
        {
            if (isDisposed)
                return;
            if (soleHolder is not null)
                soleHolder.HandleChildChanged(changed, this);
            else if (holders is { Count: > 0 })
                NotifyHolders(changed);
            if (onChanged is not null || prepareChanged is not null)
                client.RaiseChanged(this, changed);
        }

        private void NotifyHolders(NeoMember changed)
        {
            // Over a copy: a holder may take or release holds as it hears.
            int count = holders!.Count;
            NeoMember[] snapshot = System.Buffers.ArrayPool<NeoMember>.Shared.Rent(count);
            try
            {
                int index = 0;
                foreach (var pair in holders)
                    snapshot[index++] = pair.Key;
                for (index = 0; index < count; index++)
                    snapshot[index].HandleChildChanged(changed, this);
            }
            finally
            {
                System.Array.Clear(snapshot, 0, count);
                System.Buffers.ArrayPool<NeoMember>.Shared.Return(snapshot);
            }
        }

        /// <summary>The list change a queued notification carries, when this node is a list.</summary>
        internal virtual NeoListChangedArgs? PendingListChange => null;

        internal virtual void InvokeChanged(NeoMember changed, NeoListChangedArgs? listChange)
        {
            onChanged?.Invoke(changed);
        }

        internal void AssertContainingClassesCanBeConstructed()
        {
            for (NeoMember? ancestor = this; ancestor is not null; ancestor = ancestor.parent)
            {
                if (ancestor is NeoMemberClassWritable classAncestor)
                    classAncestor.AssertUnboundObjectCanBeConstructed();
            }
        }

        /// <summary>
        /// Binds <paramref name="childValueId"/> into this container's
        /// value row so a <paramref name="child"/> that minted a
        /// brand-new value (no authored default and not previously bound)
        /// becomes reachable by its stable id. Container classes
        /// (<see cref="NeoMemberClass"/> /
        /// <see cref="NeoMemberDictionary"/>) override this to write the
        /// key→id pair into their own (clone-on-write) value map and
        /// re-walk children. The base throws — leaves and list-positional
        /// entries don't bind children this way (list entries always carry
        /// an id at construction).
        /// </summary>
        internal void BindChildValueId(NeoMember child, string childValueId)
        {
            var plan = new NeoWritePlan(client);
            BindChildValueId(plan, child, childValueId);
            plan.Commit();
        }

        internal virtual void BindChildValueId(NeoWritePlan plan, NeoMember child, string childValueId)
        {
            throw new System.InvalidOperationException(
                $"Member '{member.id}' ({NeoDiagnostic.NameOf(this)}) cannot bind a child value id; "
                + "only Class and Dictionary containers bind unkeyed child values.");
        }

        /// <summary>
        /// Creates a container child in its storage's family (member storage
        /// §8.3, P93 §2.2): Immutable children are read-only, Inherit children
        /// follow this container's family, and every other storage is writable
        /// in the ownership it resolves to under this container.
        /// </summary>
        /// <param name="bindsOnRead">
        /// Build a new Class child to bind its own children when they are
        /// read, as this container does. A container that binds its children
        /// eagerly binds a shared child's whole subtree, so its listeners hear
        /// every descendant.
        /// </param>
        protected NeoMember CreateOwnedChild(
            NeoClient client,
            Member childMember,
            string? overrideValueId,
            bool writableFamily,
            bool bindsOnRead = false)
        {
            NeoMemberStorage declared = client.DeclaredStorage(childMember);
            NeoMember child =
                declared == NeoMemberStorage.Immutable
                || (declared == NeoMemberStorage.Inherit && !writableFamily)
                    ? Create(client, childMember, overrideValueId, bindsOnRead)
                    : CreateWritable(
                        client,
                        childMember,
                        overrideValueId,
                        client.ChildValueOwnership(childMember, ownership, overrideValueId),
                        bindsOnRead);
            // A text fills from its owner, so each owner of a shared row has its own.
            if (child.parent is { } owner && owner != this && child is NeoMemberString text)
                child = text.ForAnotherOwner();
            child.parent = this;
            if (!bindsOnRead && child is NeoMemberClass { BindsOnRead: true } onRead)
                onRead.BindAllChildren();
            return child;
        }

        /// <summary>
        /// Read-only factory — instantiates the matching
        /// <c>NeoMember{Kind}</c> for the given member. Use
        /// <see cref="CreateWritable"/> when constructing a writeable
        /// sub-tree (e.g., descendants of <c>NeoClient.save</c>).
        ///
        /// <para>Returns the registry-cached instance for
        /// <paramref name="member"/> + <paramref name="overrideValueId"/>
        /// when one already exists — see
        /// <see cref="NeoClient.TryGetNode"/>. Construction is the
        /// fallback when nothing is cached. Mixing
        /// <see cref="Create"/> / <see cref="CreateWritable"/> for the same
        /// key returns whichever was first; callers wanting the
        /// writeable variant should bootstrap their sub-tree through
        /// <see cref="CreateWritable"/> from the root down.</para>
        /// </summary>
        public static NeoMember Create(
            NeoClient client,
            Member member,
            string? overrideValueId) =>
            Create(client, member, overrideValueId, bindsOnRead: false);

        private static NeoMember Create(
            NeoClient client,
            Member member,
            string? overrideValueId,
            bool bindsOnRead)
        {
            if (client.TryGetNode(
                    member.RuntimeDeclarationIdentity,
                    overrideValueId,
                    NeoValueOwnership.Asset,
                    out NeoMember? existing))
            {
                return existing;
            }
            if (member is ClassMember interfaceSlot
                && HoldsInterfaceBox(client, interfaceSlot, overrideValueId, NeoValueOwnership.Asset))
                return new NeoMemberInterfaceBox(client, interfaceSlot, overrideValueId, NeoValueOwnership.Asset);
            return member switch
            {
                NullMember n => new NeoMemberNull(client, n, overrideValueId),
                BoolMember b => new NeoMemberBool(client, b, overrideValueId),
                IntMember i => new NeoMemberInt(client, i, overrideValueId),
                FloatMember f => new NeoMemberFloat(client, f, overrideValueId),
                StringMember s => s.textVariables is null
                    ? new NeoMemberString(client, s, overrideValueId)
                    : new NeoMemberTemplatedString(client, s, overrideValueId),
                DictionaryMember d => new NeoMemberDictionary(client, d, overrideValueId),
                TupleMember tuple => new NeoMemberTuple(client, tuple, overrideValueId),
                ListMember l => new NeoMemberList(client, l, overrideValueId),
                ClassMember c => new NeoMemberClass(client, c, overrideValueId, NeoValueOwnership.Asset, bindsOnRead),
                EnumMember e => new NeoMemberEnum(client, e, overrideValueId),
                LookupMember lk => new NeoMemberLookup(client, lk, overrideValueId),
                DialogueLookupMember dl => new NeoMemberDialogueLookup(client, dl, overrideValueId),
                NSPropertyMember ng => new NeoMemberNSProperty(client, ng, overrideValueId),
                NSFunctionMember nsf => new NeoMemberNSFunction(client, nsf, overrideValueId),
                FunctionMember fn => new NeoMemberFunction(client, fn, overrideValueId),
                FunctionRefMember functionRef => new NeoMemberFunctionRef(client, functionRef, overrideValueId),
                DelegateMember delegateMember => new NeoMemberDelegate(client, delegateMember, overrideValueId),
                ActionMember actionMember => new NeoMemberAction(client, actionMember, overrideValueId),
                VariantMember variantMember => new NeoMemberVariant(client, variantMember, overrideValueId),
                SpriteMember sp => new NeoMemberSprite(client, sp, overrideValueId),
                AudioMember au => new NeoMemberAudio(client, au, overrideValueId),
                Vector2Member v2 => new NeoMemberVector2(client, v2, overrideValueId),
                Vector2IntMember v2i => new NeoMemberVector2Int(client, v2i, overrideValueId),
                Vector3Member v3 => new NeoMemberVector3(client, v3, overrideValueId),
                Vector3IntMember v3i => new NeoMemberVector3Int(client, v3i, overrideValueId),
                ColorMember col => new NeoMemberColor(client, col, overrideValueId),
                DecimalMember dec => new NeoMemberDecimal(client, dec, overrideValueId),
                ObjectMember obj => new NeoMemberObject(client, obj, overrideValueId),
                GenericMember g => throw new System.InvalidOperationException(
                    $"Member '{g.id}' ({g.name}) is Generic-typed (param '{g.genericParamId}') — Generic slots must be substituted to their binding member (NeoGenericResolution.SubstituteMember) before node construction."),
                _ => throw new System.ArgumentException(
                    $"Unknown member type {NeoDiagnostic.NameOf(member)}", nameof(member)),
            };
        }

        /// <summary>
        /// Writeable factory — instantiates <c>NeoMember{Kind}Writable</c>
        /// for kinds that support write-back, falling through to the
        /// read-only variant for Null and NSProperty (which have no
        /// stored value to set).
        ///
        /// <para>Same registry-first semantics as
        /// <see cref="Create"/>: if a node is already registered for
        /// <paramref name="member"/> + <paramref name="overrideValueId"/>
        /// it's returned as-is, even if it's a read-only kind from a
        /// prior <see cref="Create"/> call.</para>
        /// </summary>
        public static NeoMember CreateWritable(
            NeoClient client,
            Member member,
            string? overrideValueId,
            NeoValueOwnership ownership = NeoValueOwnership.Session) =>
            CreateWritable(client, member, overrideValueId, ownership, bindsOnRead: false);

        /// <param name="bindsOnRead">
        /// A new Class node binds its children when they are read; see
        /// <see cref="NeoMemberClass.BindsOnRead"/>. A registered node is
        /// returned as it is.
        /// </param>
        internal static NeoMember CreateWritable(
            NeoClient client,
            Member member,
            string? overrideValueId,
            NeoValueOwnership ownership,
            bool bindsOnRead)
        {
            if (client.TryGetNode(
                    member.RuntimeDeclarationIdentity,
                    overrideValueId,
                    ownership,
                    out NeoMember? existing)
                && IsWritableCompatible(member, existing))
            {
                return existing;
            }
            if (member is ClassMember interfaceSlot
                && HoldsInterfaceBox(client, interfaceSlot, overrideValueId, ownership))
                return new NeoMemberInterfaceBox(client, interfaceSlot, overrideValueId, ownership);
            return member switch
            {
                NullMember n => new NeoMemberNull(client, n, overrideValueId, ownership),
                BoolMember b => new NeoMemberBoolWritable(client, b, overrideValueId, ownership),
                IntMember i => new NeoMemberIntWritable(client, i, overrideValueId, ownership),
                FloatMember f => new NeoMemberFloatWritable(client, f, overrideValueId, ownership),
                StringMember s => s.textVariables is null
                    ? new NeoMemberStringWritable(client, s, overrideValueId, ownership)
                    : new NeoMemberTemplatedStringWritable(client, s, overrideValueId, ownership),
                DictionaryMember d => new NeoMemberDictionaryWritable(client, d, overrideValueId, ownership),
                TupleMember tuple => new NeoMemberTupleWritable(client, tuple, overrideValueId, ownership),
                ListMember l => new NeoMemberListWritable(client, l, overrideValueId, ownership),
                ClassMember c => new NeoMemberClassWritable(client, c, overrideValueId, ownership, bindsOnRead),
                EnumMember e => new NeoMemberEnumWritable(client, e, overrideValueId, ownership),
                LookupMember lk => new NeoMemberLookupWritable(client, lk, overrideValueId, ownership),
                DialogueLookupMember dl => new NeoMemberDialogueLookupWritable(client, dl, overrideValueId, ownership),
                NSPropertyMember ng => new NeoMemberNSProperty(client, ng, overrideValueId, ownership),
                NSFunctionMember nsf => new NeoMemberNSFunction(client, nsf, overrideValueId, ownership),
                FunctionMember fn => new NeoMemberFunction(client, fn, overrideValueId, ownership),
                FunctionRefMember functionRef => new NeoMemberFunctionRef(client, functionRef, overrideValueId, ownership),
                DelegateMember delegateMember => new NeoMemberDelegateWritable(client, delegateMember, overrideValueId, ownership),
                ActionMember actionMember => new NeoMemberActionWritable(client, actionMember, overrideValueId, ownership),
                VariantMember variantMember => new NeoMemberVariantWritable(client, variantMember, overrideValueId, ownership),
                SpriteMember sp => new NeoMemberSpriteWritable(client, sp, overrideValueId, ownership),
                AudioMember au => new NeoMemberAudioWritable(client, au, overrideValueId, ownership),
                Vector2Member v2 => new NeoMemberVector2Writable(client, v2, overrideValueId, ownership),
                Vector2IntMember v2i => new NeoMemberVector2IntWritable(client, v2i, overrideValueId, ownership),
                Vector3Member v3 => new NeoMemberVector3Writable(client, v3, overrideValueId, ownership),
                Vector3IntMember v3i => new NeoMemberVector3IntWritable(client, v3i, overrideValueId, ownership),
                ColorMember col => new NeoMemberColorWritable(client, col, overrideValueId, ownership),
                DecimalMember dec => new NeoMemberDecimalWritable(client, dec, overrideValueId, ownership),
                ObjectMember obj => new NeoMemberObjectWritable(client, obj, overrideValueId, ownership),
                GenericMember g => throw new System.InvalidOperationException(
                    $"Member '{g.id}' ({g.name}) is Generic-typed (param '{g.genericParamId}') — Generic slots must be substituted to their binding member (NeoGenericResolution.SubstituteMember) before writable node construction."),
                _ => throw new System.ArgumentException(
                    $"Unknown member type {NeoDiagnostic.NameOf(member)}", nameof(member)),
            };
        }

        private static bool HoldsInterfaceBox(NeoClient client, ClassMember member, string? overrideValueId, NeoValueOwnership ownership) =>
            (overrideValueId ?? member.valueId) is { } id
            && client.TryGetValue(ownership, id, out MemberValue? row) && row.valueType is not null;

        internal static bool IsWritableCompatible(Member member, NeoMember existing)
        {
            return member switch
            {
                NullMember => existing is NeoMemberNull,
                BoolMember => existing is NeoMemberBoolWritable,
                IntMember => existing is NeoMemberIntWritable,
                FloatMember => existing is NeoMemberFloatWritable,
                StringMember => existing is NeoMemberStringWritable,
                DictionaryMember => existing is NeoMemberDictionaryWritable,
                TupleMember => existing is NeoMemberTupleWritable,
                ListMember => existing is NeoMemberListWritable,
                ClassMember => existing is NeoMemberClassWritable or NeoMemberInterfaceBox,
                EnumMember => existing is NeoMemberEnumWritable,
                LookupMember => existing is NeoMemberLookupWritable,
                DialogueLookupMember => existing is NeoMemberDialogueLookupWritable,
                NSPropertyMember => existing is NeoMemberNSProperty,
                NSFunctionMember => existing is NeoMemberNSFunction,
                FunctionMember => existing is NeoMemberFunction,
                FunctionRefMember => existing is NeoMemberFunctionRef,
                DelegateMember => existing is NeoMemberDelegateWritable,
                ActionMember => existing is NeoMemberActionWritable,
                VariantMember => existing is NeoMemberVariantWritable,
                SpriteMember => existing is NeoMemberSpriteWritable,
                AudioMember => existing is NeoMemberAudioWritable,
                Vector2Member => existing is NeoMemberVector2Writable,
                Vector2IntMember => existing is NeoMemberVector2IntWritable,
                Vector3Member => existing is NeoMemberVector3Writable,
                Vector3IntMember => existing is NeoMemberVector3IntWritable,
                ColorMember => existing is NeoMemberColorWritable,
                DecimalMember => existing is NeoMemberDecimalWritable,
                ObjectMember => existing is NeoMemberObjectWritable,
                GenericMember => false,
                _ => false,
            };
        }
    }

    // An interface collection entry can hold a box. Keep its declared
    // interface and raw row; it has no class schema or child members.
    internal sealed class NeoMemberInterfaceBox : NeoMember<ClassMember, MemberValue>
    {
        internal NeoMemberInterfaceBox(NeoClient client, ClassMember member, string? valueId, NeoValueOwnership ownership)
            : base(client, member, valueId, ownership) { }
    }

    /// <summary>
    /// Read-only marker node for native Function members. Function
    /// members describe callable schema members and intentionally have no
    /// backing value row.
    /// </summary>
    public sealed class NeoMemberFunction : NeoMember
    {
        public new FunctionMember member => (FunctionMember)base.member;

        public NeoMemberFunction(
            NeoClient client,
            FunctionMember member,
            string? overrideValueId,
            NeoValueOwnership ownership = NeoValueOwnership.Asset)
            : base(client, member, overrideValueId, ownership)
        {
            client.RegisterNode(this);
        }
    }

    /// <summary>
    /// Typed intermediate for the <see cref="NeoMember"/> hierarchy.
    /// Carries the kind-specific <typeparamref name="TMember"/> /
    /// <typeparamref name="TValue"/> bindings and overrides the
    /// abstract base properties with covariant typed returns (C# 9+),
    /// so a downcast through pattern-matching gives strongly-typed
    /// access without a second cast.
    ///
    /// <para>Subclasses extend this with the matching DTO pair, e.g.
    /// <c>NeoMemberString : NeoMember&lt;StringMember, StringMemberValue&gt;</c>.
    /// Read-only by default; the <c>*Writable</c> variants add a typed
    /// <c>Set</c> (or <c>Add</c>/<c>Insert</c>/<c>RemoveAt</c> for
    /// collection classes) that funnels through
    /// <c>client.SetSaveValue</c> / <c>client.AddSaveValue</c>.</para>
    /// </summary>
    public abstract class NeoMember<TMember, TValue> : NeoMember, INeoWritableValueListener
        where TMember : Member
        where TValue : MemberValue
    {
        /// <summary>
        /// Typed accessor for <see cref="NeoMember.member"/>.
        /// Shadows the base via <c>new</c> — calls through a
        /// pattern-matched typed reference resolve here; calls
        /// through a plain <see cref="NeoMember"/> reference resolve
        /// to the base's untyped property. Both return the same
        /// underlying instance — the value is set once via the base
        /// ctor (get-only), no setter shadow needed.
        /// </summary>
        public new TMember member => (TMember)base.member;

        /// <summary>
        /// Typed accessor for <see cref="NeoMember.value"/>.
        /// Shadows the base via <c>new</c> for the same reason as
        /// <see cref="member"/>.
        /// </summary>
        public new TValue? value
        {
            get => (TValue?)base.value;
            protected set => base.value = value;
        }

        /// <summary>
        /// Resolves the current value-id via the chain:
        /// <c>overrideValueId</c> (the id this node was bound to by its
        /// parent's value-map) → authored <c>member.valueId</c> (the
        /// authored default, used by the root and by directly-resolved
        /// members). Returns null if nothing is bound.
        ///
        /// <para>Value ids are stable instance identities: a Save/Session
        /// shadows an authored value at the <b>same</b> id, so resolution
        /// is identical for asset/save/session — the per-ownership choice
        /// of which row wins happens in
        /// <see cref="NeoClient.TryGetOverlaidValue"/>. There is no longer
        /// an <c>memberValueOverrides</c> indirection hop.</para>
        /// </summary>
        protected string? valueId => overrideValueId ?? boundValueId ?? member.valueId;

        /// <summary>
        /// Id minted by <see cref="BindNewValue"/> for a <b>parentless</b>
        /// node that had no authored default (a standalone writable root in
        /// isolation — real saves hang every value off a root that carries
        /// an authored <c>valueId</c>). Kept in-memory on the node rather
        /// than in a shared member-keyed map, so it never mis-keys
        /// sibling collection items that share a template member id.
        /// </summary>
        private string? boundValueId;

        /// <summary>
        /// Live read of the bound value through
        /// <see cref="NeoClient.TryGetValue{T}"/>. Returns null when
        /// no value is stored. Used to refresh the cached value after
        /// a Set creates a new row.
        /// </summary>
        protected TValue? valueData
        {
            get
            {
                var resolvedValueId = valueId;
                if (resolvedValueId is null)
                {
                    MemberValue? row = MemberValueFactory.CreateFromDefault(
                        member,
                        DefaultValueId(member.id),
                        member.createdAt,
                        member.updatedAt);
                    if (row is not null)
                        row.typeSource = NeoTypeSources.DefaultRootTypeSource(client, member, row);
                    return row as TValue;
                }

                // The untyped read, cast once: this body is shared across
                // instantiations, so a generic call from it is a runtime
                // generic-context lookup. The node spares the id lookup.
                if (valueNode is not null && valueNode.id != resolvedValueId)
                    valueNode = null;
                return client.ReadOverlaidValue(ownership, resolvedValueId, ref valueNode) as TValue;
            }
        }

        public NeoMember(
            NeoClient client,
            TMember member,
            string? overrideValueId,
            NeoValueOwnership ownership = NeoValueOwnership.Asset)
            : base(client, member, overrideValueId, ownership)
        {
            InitFromValueData();
            // Subscribe before registering so the first value-row change is
            // observable from the moment the node exists.
            SubscribeToValueChanges();
            // Last step in the base ctor — children walked from a
            // collection-type derived ctor body run after this, but they
            // register under their own keys, so registration order is
            // parent-then-children which is what consumers expect when
            // walking the registry.
            client.RegisterNode(this);
        }

        public NeoMember(
            NeoClient client,
            string memberId,
            string? overrideValueId,
            NeoValueOwnership ownership = NeoValueOwnership.Asset)
            : base(client, ResolveMember(client, memberId), overrideValueId, ownership)
        {
            InitFromValueData();
            SubscribeToValueChanges();
            client.RegisterNode(this);
        }

        public override void Dispose()
        {
            if (isDisposed)
                return;
            UnsubscribeFromValueChanges();
            base.Dispose();
        }

        // The value id this node listens to, if any. The node is its own
        // listener, so subscribing allocates no delegate.
        private string? subscribedValueId;

        private void SubscribeToValueChanges()
        {
            UnsubscribeFromValueChanges();
            if (valueId is not string id)
                return;
            subscribedValueId = id;
            client.AddWritableValueListener(id, this);
        }

        private void UnsubscribeFromValueChanges()
        {
            if (subscribedValueId is null)
                return;
            client.RemoveWritableValueListener(subscribedValueId, this);
            subscribedValueId = null;
        }

        void INeoWritableValueListener.OnWritableValueChanged(NeoValueOwnership ownership, string valueId) =>
            HandleWritableValueChanged(ownership, valueId);

        private void HandleWritableValueChanged(
            NeoValueOwnership changedOwnership,
            string changedValueId)
        {
            if (isDisposed || changedOwnership != ownership)
                return;
            if (changedValueId != valueId)
                return;
            // A removed bound value has no declaration-default object to
            // reconstruct. Retire all live subscribers, including projections
            // replaced in the node cache but still held by their caller.
            if (this is NeoMemberClass
                && !client.TryGetOverlaidValue(ownership, changedValueId, out MemberValue? _))
            {
                value = null;
                Dispose();
                return;
            }
            // A collection's own mutator publishes one precise change after
            // its multi-row write. Every other writer (NeoScript, another
            // node over the same row, live-save reconciliation) has no such
            // frame, so the node must refresh and notify here.
            if (client.PublishingPlan?.IsReportingOwnChange(this) == true)
            {
                RefreshValueIdChain();
                return;
            }
            OnValueIdChainChanged();
        }

        /// <summary>
        /// Called when this node's bound value row changes (its
        /// <see cref="valueId"/> was written, shadowed, or its shadow
        /// dropped). Default implementation refreshes <see cref="value"/>
        /// from <see cref="valueData"/> (so it tracks the row, including
        /// becoming null when the shadow is cleared and there is no authored
        /// default). Collection-kind subclasses override to also re-walk
        /// their children.
        ///
        /// <para><b>This is where a write to an already-bound row notifies
        /// from.</b> <c>NeoClient.SetWritableValue</c> always raises
        /// <c>OnWritableValueChanged</c>, every node subscribes to it in its
        /// ctor, and a leaf's <c>Set</c> writes at its own
        /// <see cref="valueId"/> — so the notification is already delivered by
        /// the time <c>Set</c> returns. A <c>Set</c> that also called
        /// <see cref="NeoMember.NotifyChanged()"/> after writing therefore
        /// delivered every leaf write twice; none of them do any more.
        /// <see cref="BindNewValue"/> is the exception and still notifies
        /// explicitly: it publishes the row <i>before</i> the node's own
        /// resolution chain points at it, so this handler filters that raise
        /// out as "not my value id".</para>
        ///
        /// <para>Why it matters beyond tidiness: P42's write-through field
        /// setters route <c>obj.Position.y = 1f</c> through the leaf's
        /// <c>Set</c>, while a whole-value <c>obj.Position = v</c> goes
        /// through <c>NeoMemberClass.SetSerializedValue</c>, which deliberately
        /// leaves notification to a live child (see its <c>ChildBubbledOwnChange</c>
        /// check). The duplicate made the two spellings of the same write
        /// notify a different number of times.</para>
        /// </summary>
        protected virtual void OnValueIdChainChanged()
        {
            RefreshValueIdChain();
            NotifyChanged();
        }

        internal override void RefreshCommittedValue() => RefreshValueIdChain();

        protected virtual void RefreshValueIdChain()
        {
            value = valueData;
            RefreshPartialLeafValue(value is null);
        }

        /// <summary>
        /// Static helper for the memberId-based ctor — resolves the
        /// <typeparamref name="TMember"/> from the client up-front so
        /// it can be passed to the base ctor (which initializes the
        /// get-only <see cref="NeoMember.member"/> property).
        /// </summary>
        private static TMember ResolveMember(NeoClient client, string memberId)
        {
            if (!client.TryGetMember(memberId, out TMember? resolved))
            {
                throw new System.ArgumentException(
                    $"No {NeoDiagnostic.NameOf(typeof(TMember))} for member {memberId}",
                    nameof(memberId));
            }
            return resolved;
        }

        private void InitFromValueData()
        {
            var data = valueData;
            RefreshPartialLeafValue(data is null);
            if (data is null)
                BuildEmptyData();
            else
                Initialize(data);
        }

        /// <summary>
        /// Keeps <see cref="NeoMember.partialLeafValue"/> in step with
        /// <see cref="value"/>. A P42 <c>~partial</c> envelope row can never
        /// satisfy this node's <typeparamref name="TValue"/> (the node type
        /// comes from the member declaration kind, the row type from the JSON
        /// shape), so <see cref="valueData"/> resolves it as null and the row
        /// would otherwise be invisible. When the typed resolution came back
        /// empty we re-probe the same id for a partial row; when it did not,
        /// there is by definition no partial and the field is cleared.
        ///
        /// <para><paramref name="typedResolutionWasEmpty"/> is passed in
        /// rather than re-read so this costs one extra dictionary lookup only
        /// on the already-unbound path.</para>
        /// </summary>
        private void RefreshPartialLeafValue(bool typedResolutionWasEmpty)
        {
            if (!typedResolutionWasEmpty)
            {
                partialLeafValue = null;
                return;
            }
            var resolvedValueId = valueId;
            if (resolvedValueId is null)
            {
                partialLeafValue = null;
                return;
            }
            partialLeafValue = client.TryGetOverlaidValue(
                ownership,
                resolvedValueId,
                out PartialLeafMemberValue? partial)
                ? partial
                : null;
        }

        /// <summary>
        /// Re-reads the current value through the resolution chain
        /// and re-runs <see cref="Initialize"/> if a value is now
        /// bound. Writable variants call this after creating a new
        /// top-level row so the cached <c>value</c> and any
        /// child-tree state are in sync.
        /// </summary>
        protected void RefreshFromValueData()
        {
            var data = valueData;
            if (data is not null)
            {
                // A whole value now resolves here, so any partial envelope
                // this node was previously exposing is superseded.
                partialLeafValue = null;
                Initialize(data);
            }
        }

        /// <summary>
        /// Returns a detached write candidate at this node's stable row id.
        /// The store and live node remain unchanged until SetWritableValue
        /// publishes the candidate. Missing bindings are minted
        /// by the caller through BindNewValue.
        /// </summary>
        protected TValue? EnsureWritableValue() => EnsureWritableValue(sharesArrayEntries: false);

        private void RequireMutableStaticValue()
        {
            // readonly guards the slot: a class handle's fields and a collection's
            // entries stay writable.
            if (member is not (ClassMember or ListMember or DictionaryMember)
                && member.Modifier == NeoMemberModifierKind.Static
                && member.Mutability == NeoMemberMutabilityKind.ReadOnly)
                throw new System.InvalidOperationException(
                    $"Static member '{member.name}' is read-only and is set only in its initializer.");
        }

        /// <param name="sharesArrayEntries">See <see cref="NeoClient.CloneRowForWrite"/>.</param>
        private protected TValue? EnsureWritableValue(bool sharesArrayEntries)
        {
            RequireMutableStaticValue();
            if (ownership == NeoValueOwnership.Asset)
                return value;
            string? id = valueId;
            if (id is null)
                return null;
            TValue? source;
            if (!client.TryGetWritableValue(ownership, id, out source)
                && !client.TryGetOverlaidValue(ownership, id, out source))
                return null;
            var candidate = (TValue)client.CloneRowForWrite(source!, sharesArrayEntries);
            candidate.mark = null;
            return candidate;
        }

        /// <summary>
        /// Publishes a candidate from <see cref="EnsureWritableValue"/> whose
        /// <c>value</c> changed: a leaf store when the committed row allows
        /// it, otherwise the full write plan.
        /// </summary>
        protected void PublishWritableValue(TValue writable)
        {
            if (!client.TryWriteLeaf(ownership, writable, member, "value"))
                client.SetWritableValue(ownership, writable, "value");
        }

        /// <summary>Commits a write whose change this node publishes itself.</summary>
        private protected void CommitOwnChange(NeoWritePlan plan)
        {
            plan.ReportsOwnChange(this);
            plan.Commit();
        }

        /// <summary>
        /// Persists a freshly-minted <paramref name="newRow"/> for a node
        /// that had no bound value, then binds its id into the parent
        /// container's value map (via <see cref="BindChildValueId"/>) so it
        /// is reachable by the parent's stable reference. The bind re-walks
        /// the parent's children, which replaces this (now-stale) node with
        /// one bound to <paramref name="newRow"/>'s id; callers re-fetch
        /// through the parent. Throws when there is no parent to bind into
        /// (a value-less root — which shouldn't occur for valid projects,
        /// whose roots carry an authored <c>valueId</c>).
        /// </summary>
        /// <param name="sharesArrayEntries">See <see cref="NeoClient.CloneRowForWrite"/>.</param>
        private protected TValue? WritableCandidate(NeoWritePlan plan, bool sharesArrayEntries = false)
        {
            RequireMutableStaticValue();
            string? id = plan.TryGetNodeBinding(this, out string? plannedId) ? plannedId : valueId;
            if (id is not null && plan.Resolve(ownership, id) is TValue candidate)
                return (TValue)client.CloneRowForWrite(candidate, sharesArrayEntries);
            return EnsureWritableValue(sharesArrayEntries);
        }

        /// <summary>
        /// A writable culture or number format's C# writes are writes to its
        /// slot (§12.1), so a writable node hands out a row its own store
        /// holds. One it inherits, such as an Asset default, is copied into
        /// the store, and a member default with no row is bound to a new row,
        /// as a vector write through either does. Neither copy changes the
        /// value, so neither notifies. C# writes to a row already held are
        /// published here and at commit.
        /// </summary>
        internal MemberValue OwnHeldPayload(PayloadMemberValue row)
        {
            if (valueId is null)
            {
                var bound = (PayloadMemberValue)client.CloneRowForWrite(row);
                bound.id = System.Guid.NewGuid().ToString();
                bound.typeSource = null;
                var plan = new NeoWritePlan(client);
                BindNewValue(plan, (TValue)(MemberValue)bound);
                plan.SilenceRows();
                plan.Commit();
                return bound;
            }
            if (client.HasWritableValue(ownership, row.id))
                return client.InScriptWrites ? row : client.PublishHeldPayloadWrite(ownership, row) ?? row;
            client.EnsureWritableShadow(ownership, row.id);
            RefreshCommittedValue();
            return (MemberValue?)value ?? row;
        }

        protected void BindNewValue(TValue newRow)
        {
            var plan = new NeoWritePlan(client);
            BindNewValue(plan, newRow);
            plan.Commit();
        }

        private protected void BindNewValue(NeoWritePlan plan, TValue newRow)
        {
            RequireMutableStaticValue();
            if (ownership == NeoValueOwnership.Asset)
                throw new System.InvalidOperationException($"Cannot bind a new value on an asset-owned member '{member.id}'.");
            parent?.AssertContainingClassesCanBeConstructed();
            plan.Set(ownership, newRow);
            plan.BindNode(this, newRow.id);
            plan.AfterCommit(() =>
            {
                value = newRow;
                boundValueId = newRow.id;
                SubscribeToValueChanges();
            });
            if (parent is not null)
                parent.BindChildValueId(plan, this, newRow.id);
            else
                NeoTypeSources.PlaceCreatedRoot(client, plan, newRow.id, member);
        }

        /// <summary>
        /// Override on collection classes to spin up children.
        /// Default no-op; the <c>BuildEmpty</c> path is for read-only
        /// instances where there's nothing to initialize. Saved
        /// variants may pre-allocate.
        /// </summary>
        virtual protected void BuildEmptyData()
        {
        }

        /// <summary>
        /// Override on collection classes to walk the value's children
        /// and instantiate <see cref="NeoMember"/> instances under
        /// them. Always call <c>base.Initialize(value)</c> first to
        /// cache the value reference.
        /// </summary>
        virtual protected void Initialize(TValue value)
        {
            this.value = value;
            NotifyChanged();
        }
    }
}
