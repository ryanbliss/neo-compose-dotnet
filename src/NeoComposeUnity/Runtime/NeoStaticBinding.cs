// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    /// <summary>
    /// Runtime view of one class-owned Class member. The stable identity is the
    /// member id; <see cref="ValueId"/> is resolved live from the selected
    /// Save/Session binding map (or the authored fallback), so rebinding never
    /// requires replacing generated static API state.
    /// </summary>
    public sealed class NeoStaticBinding
    {
        private readonly NeoClient client;
        private readonly Member member;
        internal Member Member => member;
        internal IReadOnlyDictionary<string, NeoGenericEnvEntry> GenericEnvironment => construction is null
            ? NeoGenericResolution.EmptyEnv : NeoInterfaceDispatch.Of(client).Environment(construction);
        private readonly TypeBinding? construction;

        internal NeoStaticBinding(NeoClient client, Member member, TypeBinding construction)
        {
            this.client = client;
            this.member = member;
            this.construction = construction;
            Ownership = client.ResolveStaticOwnership(member);
        }

        private bool Resolve([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? valueId) => construction is null
            ? client.TryResolveStaticBinding(member, Ownership, readKey ??= client.StaticReadKey(member.id, Ownership), out valueId)
            : client.TryResolveConstructionBinding(member, Ownership, construction, out valueId);

        // The key a read of the binding notes, and the node of the row last read through it.
        private string? readKey;
        private string? rowId;
        private NeoValueNode? rowNode;

        /// <summary>The row <paramref name="valueId"/>, the binding's target, names.</summary>
        internal MemberValue? ReadRow(string valueId)
        {
            // An external scalar has no owned children or key identity. Do not
            // suppress arbitrary row reads made through a reference or a getter.
            if (client.HeldMemberReads != null && member is IntMember or FloatMember or BoolMember or StringMember)
            {
                var external = client.HashStaticReads ??= client.RentIdSet();
                external.Add(valueId);
                if (readKey != null)
                    external.Add(readKey);
            }
            if (!ReferenceEquals(rowId, valueId))
            {
                rowId = valueId;
                rowNode = null;
            }
            return client.ReadOverlaidValue(Ownership, valueId, ref rowNode);
        }

        /// <summary>The node of the row <see cref="ReadRow"/> last read, which remembers its unwrapped value.</summary>
        internal NeoValueNode? RowNode => rowNode;

        private void RecordAssignment(NeoWritePlan plan)
        {
            if (construction is not null && !client.IsInitializingStaticConstruction(construction))
                plan.AfterCommit(() => client.QueueStaticChange(member.id, construction));
        }

        private void Bind(NeoWritePlan plan, string? valueId)
        {
            RecordAssignment(plan);
            if (construction is null)
                plan.Bind(Ownership, member.id, true, valueId);
            else
                plan.BindConstruction(Ownership, member.id, construction, valueId);
        }
        // The registered node last resolved, reused while the binding still targets its row.
        private NeoMember? boundNode;

        internal NeoStaticBinding(
            NeoClient client,
            string memberId)
        {
            this.client = client ?? throw new System.ArgumentNullException(nameof(client));
            if (!client.TryGetMember(memberId, out Member? resolvedMember))
            {
                throw new System.ArgumentException(
                    $"No member exists for static binding '{memberId}'.",
                    nameof(memberId));
            }
            member = resolvedMember;
            Ownership = client.ResolveStaticOwnership(member);
        }

        internal void RequireOwnership(NeoValueOwnership expectedOwnership)
        {
            if (Ownership != expectedOwnership)
            {
                throw new System.InvalidOperationException(
                    $"Static member '{member.name}' resolves to {Ownership} storage, but generated code expected {expectedOwnership}. Regenerate the Unity classes from the current project schema.");
            }
        }

        public string MemberId => member.id;
        public NeoValueOwnership Ownership
        {
            get;
        }

        /// <summary>The currently selected target id, or null when unset.</summary>
        public string? ValueId
        {
            get
            {
                client.EnsureNotDisposed();
                Resolve(out string? valueId);
                return valueId;
            }
        }

        /// <summary>
        /// The row a payload write replaces in place, or null for a new row.
        /// An object static holding a class value names that value by
        /// reference, so a payload write rebinds instead of overwriting it
        /// (P127 §1.2).
        /// </summary>
        internal string? PayloadValueId
        {
            get
            {
                if (!Resolve(out string? valueId))
                    return null;
                bool holdsClassValue = member is ObjectMember
                    && client.TryGetOverlaidValue(Ownership, valueId, out MemberValue? row)
                    && row is ObjectMemberValue { valueType: null }
                    && !string.IsNullOrEmpty(row.classId);
                return holdsClassValue ? null : valueId;
            }
        }

        /// <summary>
        /// Resolves the current target as the requested member wrapper.
        /// Returns false for an ordinary optional/unset binding. A dangling
        /// target or a node-kind mismatch is reported as corrupt project/save
        /// data rather than being silently materialized.
        /// </summary>
        public bool TryGetNode<TNode>(
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TNode? node)
            where TNode : NeoMember
        {
            node = null;
            client.EnsureNotDisposed();
            if (!Resolve(out string? valueId))
            {
                return false;
            }
            if (!client.TryGetOverlaidValue(Ownership, valueId, out MemberValue? _))
            {
                throw new System.InvalidOperationException(
                    $"Static member '{member.name}' is bound to missing value '{valueId}'.");
            }
            // A replay registers its nodes privately, so it never reuses or keeps one.
            NeoMember resolved;
            if (boundNode is { IsRegisteredWithClient: true, isDisposed: false } bound
                && bound.overrideValueId == valueId
                && !client.IsInCandidateReplay)
            {
                resolved = bound;
            }
            else
            {
                resolved = Ownership == NeoValueOwnership.Asset
                    ? NeoMember.Create(client, member, valueId)
                    : NeoMember.CreateWritable(client, member, valueId, Ownership);
                boundNode = client.IsInCandidateReplay ? null : resolved;
            }
            if (resolved is not TNode typed)
            {
                throw new System.InvalidOperationException(
                    $"Static member '{member.name}' resolved {NeoDiagnostic.NameOf(resolved)}; generated code expected {NeoDiagnostic.NameOf(typeof(TNode))}.");
            }
            node = typed;
            return true;
        }

        public TNode GetRequiredNode<TNode>()
            where TNode : NeoMember
        {
            if (TryGetNode(out TNode? node))
                return node;
            throw new System.InvalidOperationException(
                $"Required static member '{member.name}' has no bound value.");
        }

        /// <summary>
        /// Returns the current node or an unbound empty view. Collection and
        /// multi-select generated getters use this to preserve their ordinary
        /// non-null wrapper shape without turning a read into materialization;
        /// their mutation callback calls <see cref="GetOrCreateWritableNode{TNode}"/>
        /// when the first write actually occurs.
        /// </summary>
        public TNode GetNodeOrEmpty<TNode>()
            where TNode : NeoMember
        {
            if (TryGetNode(out TNode? node))
                return node;
            string syntheticValueId = $"__neo_unset_static:{member.id}";
            NeoMember empty = Ownership == NeoValueOwnership.Asset
                ? NeoMember.Create(client, member, syntheticValueId)
                : NeoMember.CreateWritable(
                    client,
                    member,
                    syntheticValueId,
                    Ownership);
            if (empty is not TNode typed)
            {
                throw new System.InvalidOperationException(
                    $"Static member '{member.name}' empty view resolved {NeoDiagnostic.NameOf(empty)}; generated code expected {NeoDiagnostic.NameOf(typeof(TNode))}.");
            }
            return typed;
        }

        /// <summary>
        /// Returns a writable target, materializing and binding a fresh ordinary
        /// value row when the static member is currently unset. Used by mutable
        /// collection wrappers, whose first operation must create their
        /// container before applying the mutation.
        /// </summary>
        public TNode GetOrCreateWritableNode<TNode>(object? initialValue)
            where TNode : NeoMember
        {
            // readonly guards a collection's slot, not its membership, so an
            // unset readonly collection static publishes its initial value here.
            EnsureWritable(initializing: member is ListMember or DictionaryMember);
            if (!TryGetNode(out TNode? node))
            {
                var plan = new NeoWritePlan(client);
                PrepareInitialValue(plan, initialValue);
                plan.Commit();
                if (!TryGetNode(out node))
                {
                    throw new System.InvalidOperationException(
                        $"Static member '{member.name}' could not materialize a writable value.");
                }
            }
            return node;
        }

        /// <summary>
        /// Writes a scalar/struct-like payload. Existing targets keep their
        /// value id; an unset member receives a fresh ordinary id. Optional
        /// null clears the binding (a binding tombstone), rather than creating
        /// a typeless/null synthetic row.
        /// </summary>
        public void SetValue(NeoValueWritePayload? payload) => SetValue(payload, out _);

        /// <inheritdoc cref="SetValue(NeoValueWritePayload)"/>
        /// <param name="movedValueIds">The rows a bound reference moved here rather than copied; null when none moved.</param>
        internal void SetValue(NeoValueWritePayload? payload, out HashSet<string>? movedValueIds)
        {
            EnsureWritable();
            movedValueIds = null;
            client.RequireStoredValue(member, payload);
            if (payload?.isValueReference == true)
            {
                movedValueIds = BindValueReference(payload);
                return;
            }
            if (payload is null || payload.isNull)
            {
                // P112 §4.1: only a class static unbinds; any other keeps
                // its row, which references to it keep naming.
                if (member is not ClassMember && Resolve(out _))
                    WritePayload(null);
                else
                    Clear();
                return;
            }
            client.RequireNoGenericStaticTargets(member, null, member.name, payload);
            WritePayload(payload.value);
        }

        /// <summary>P112 §2.2. Binds an unbound static to an empty row at its derived id.</summary>
        internal void BindEmpty()
        {
            EnsureWritable();
            if (Resolve(out _))
                return;
            WritePayload(null);
        }

        /// <summary>
        /// Rebinds a Class static member to the incoming value's existing id.
        /// The value is never silently re-id'd or deep-copied merely because it
        /// became a static root.
        /// </summary>
        public void BindValue(INeoValueReference? value)
        {
            EnsureWritable();
            if (value is null)
            {
                Clear();
                return;
            }
            BindValueReference(NeoValueWritePayload.FromValueReference(
                NeoGeneratedTypesSupport.LookupSelectionId(value.valueId),
                value));
        }

        /// <summary>Writes an explicit null binding tombstone.</summary>
        public void Clear()
        {
            EnsureWritable();
            if (construction is null)
                client.SetStaticBinding(member.id, Ownership, null);
            else
            {
                var plan = new NeoWritePlan(client);
                Bind(plan, null);
                plan.Commit();
            }
        }

        /// <summary>
        /// Deletes the runtime binding entry so the authored
        /// <see cref="Member.valueId"/> is visible again. This is distinct
        /// from <see cref="Clear"/>.
        /// </summary>
        public bool RestoreAuthored()
        {
            EnsureWritable();
            return client.RestoreStaticBinding(member.id, Ownership);
        }

        private void WritePayload(object? payload)
        {
            // A scalar over the row a plain static holds is the only row the
            // plan below would stage, and commits as that plan would.
            if (construction is null && payload is not (null or NeoValuePayload) && PayloadValueId is not null)
            {
                long baseRevision = client.WriteRevision;
                EnsureWritable();
                MemberValue row = PayloadRow(null, payload, freshRow: false, out _);
                if (client.TryReplaceStoredLeaf(Ownership, row, member, baseRevision))
                    return;
            }
            var plan = new NeoWritePlan(client);
            PreparePayload(plan, payload);
            plan.Commit();
        }

        /// <param name="freshRow">The static lets go of its row, which another slot still holds, and binds a new one (P127 §8.1).</param>
        internal string PreparePayload(NeoWritePlan plan, object? payload,
            System.Action<System.Collections.Generic.IReadOnlyList<string>>? beforeRemovals = null,
            bool freshRow = false)
        {
            EnsureWritable();
            return PreparePayloadCore(plan, payload, beforeRemovals, freshRow);
        }

        // Only the construction initializer can publish a read-only slot's initial value.
        internal string PrepareInitialValue(NeoWritePlan plan, object? payload)
        {
            EnsureWritable(initializing: true);
            return PreparePayloadCore(plan, payload, null);
        }

        private string PreparePayloadCore(NeoWritePlan plan, object? payload,
            System.Action<System.Collections.Generic.IReadOnlyList<string>>? beforeRemovals,
            bool freshRow = false)
        {
            MemberValue row = PayloadRow(plan, payload, freshRow, out string? currentValueId);
            string valueId = row.id;
            client.StageInPlaceReplacement(plan, Ownership, row, member, beforeRemovals: beforeRemovals);
            if (currentValueId is null)
                Bind(plan, valueId);
            if (construction is null)
                NeoTypeSources.PlaceCreatedRoot(client, plan, valueId, member);
            else
                NeoTypeSources.PlaceStaticConstructionRoot(client, plan, valueId, member, construction);
            RecordAssignment(plan);
            return valueId;
        }

        /// <summary>
        /// The row a payload write stores: at the id the static holds, or a
        /// first row's id.
        /// </summary>
        /// <param name="plan">The plan a payload's own rows are staged into; null when the payload carries none.</param>
        /// <param name="currentValueId">The id the static holds and the row keeps, or null for a first row.</param>
        private MemberValue PayloadRow(NeoWritePlan? plan, object? payload, bool freshRow, out string? currentValueId)
        {
            NeoTimestamp nowIso = NeoTimestamp.Now();
            string valueId;
            NeoTimestamp createdAt = nowIso;
            MemberValue? previous = null;
            currentValueId = freshRow ? null : PayloadValueId;
            if (currentValueId is not null)
            {
                valueId = currentValueId;
                if (!client.TryGetOverlaidValue(Ownership, valueId, out previous))
                {
                    throw new System.InvalidOperationException(
                        $"Static member '{member.name}' is bound to missing value '{valueId}'.");
                }
                createdAt = previous.createdAt;
            }
            else
            {
                // P112 §4.1: a slot's first row is created at its derived
                // id, which references formed before it already name. A
                // class static is a handle and gets a fresh id.
                valueId = construction is not null || member is ClassMember || freshRow
                    ? System.Guid.NewGuid().ToString()
                    : NeoScript.NSGetterEvaluator.StaticSlotId(member.id);
            }

            if (plan is not null)
                client.StageWritablePayloadRows(plan, Ownership, payload);
            MemberValue row = MemberValueFactory.Create(
                member,
                payload,
                valueId,
                createdAt,
                nowIso);
            string? declaredMapKey = client.ResolveStaticMapKey(member);
            if (previous is not null)
            {
                row.containerId = previous.containerId;
                row.mapKey = previous.mapKey;
            }
            else
            {
                row.mapKey = declaredMapKey;
            }
            if (row.mapKey != declaredMapKey)
            {
                throw new System.InvalidOperationException(
                    $"Static member '{member.name}' resolves to storage partition '{declaredMapKey ?? "main"}', but its existing value '{valueId}' is stamped '{row.mapKey ?? "main"}'.");
            }
            return row;
        }

        private HashSet<string>? BindValueReference(NeoValueWritePayload payload)
        {
            // Object statics bind class values and released collection boxes by reference.
            // A boxed list has an array row with the held type, unlike an ordinary list.
            // A collection static takes an unplaced collection's row (P127 §8.1).
            if (member is not (ClassMember or ObjectMember { objectType: null } or ListMember or DictionaryMember))
            {
                throw new System.InvalidOperationException(
                    $"Static member '{member.name}' is not Class-valued and cannot bind a value reference.");
            }
            string sourceValueId = payload.valueId
                ?? throw new System.InvalidOperationException(
                    $"Static member '{member.name}' received a value reference without an id.");
            if (!client.TryGetValue(sourceValueId, out MemberValue? sourceRow)
                || (member is ClassMember && sourceRow is not ObjectMemberValue)
                || (member is ObjectMember && sourceRow is not (ObjectMemberValue or ArrayMemberValue { valueType: { Head: { Type: MemberKind.List } } })))
            {
                throw new System.InvalidOperationException(
                    $"Cannot bind static member '{member.name}' to missing Class value '{sourceValueId}'.");
            }
            if (member is ClassMember classMember)
            {
                string actualClassId = classMember.RowClassId(sourceRow.classId);
                if (!client.SlotNamesClass(classMember, actualClassId))
                {
                    throw new System.InvalidOperationException(
                        $"Cannot bind static member '{member.name}' ({classMember.DeclaredTypeId}) to incompatible runtime class '{actualClassId}'.");
                }
                client.RequireSlotAdmits(classMember, null, member.name, payload, NeoGenericResolution.EmptyEnv);
            }

            var plan = new NeoWritePlan(client);
            string importedValueId = sourceValueId;
            HashSet<string>? movedValueIds = null;
            // A static takes a same-store row as a slot does: a row another
            // parent owns needs Clone() (P109 §4).
            if (client.TryGetValueOwnership(
                    sourceValueId,
                    out NeoValueOwnership sourceOwnership)
                && sourceOwnership != NeoValueOwnership.Asset)
            {
                importedValueId = client.ImportValueReference(
                    plan, Ownership,
                    sourceValueId,
                    out movedValueIds,
                    ValueId, destinationMemberId: member.id);
            }
            string? expectedMapKey = client.ResolveStaticMapKey(member);
            if (!plan.TryGet(
                    Ownership,
                    importedValueId,
                    out MemberValue? importedRow))
            {
                throw new System.InvalidOperationException(
                    $"Static member '{member.name}' imported missing value '{importedValueId}'.");
            }
            // Static bindings may alias existing roots. Only a detached writable
            // graph is being adopted; an alias cannot move its owner's partition.
            bool canAdopt;
            using (client.ReadCandidate(plan))
                canAdopt = sourceOwnership != NeoValueOwnership.Asset
                    && !client.TryFindOwnedParent(Ownership, importedValueId, out _);
            if (canAdopt)
            {
                client.RestampAdoptedGraph(plan, Ownership, importedValueId, member, expectedMapKey, new());
                importedRow = plan.Resolve(Ownership, importedValueId);
            }
            if (!string.IsNullOrEmpty(importedRow!.mapKey)
                && importedRow.mapKey != expectedMapKey)
            {
                throw new System.InvalidOperationException(
                    $"Static member '{member.name}' cannot bind value '{importedValueId}' from storage partition '{importedRow.mapKey}' to '{expectedMapKey ?? "main"}'.");
            }
            if (importedRow.mapKey != expectedMapKey)
            {
                MemberValue stamped = client.CloneRowForWrite(importedRow);
                stamped.mapKey = expectedMapKey;
                plan.Set(Ownership, stamped);
            }
            Bind(plan, importedValueId);
            NeoTypeSources.PlaceCreatedRoot(client, plan, importedValueId, member);
            if (movedValueIds is not null)
            {
                plan.AfterCommit(() => payload.RetargetMovedReference(
                    client, member, importedValueId, Ownership));
            }
            plan.Commit();
            return movedValueIds;
        }

        private void EnsureWritable(bool initializing = false)
        {
            client.EnsureNotDisposed();
            if (!initializing && member.Mutability == NeoMemberMutabilityKind.ReadOnly)
            {
                throw new System.InvalidOperationException(
                    $"Static member '{member.name}' is read-only and is set only in its initializer.");
            }
            if (Ownership == NeoValueOwnership.Asset)
            {
                throw new System.InvalidOperationException(
                    $"Static member '{member.name}' is Immutable and cannot be written at runtime.");
            }
        }
    }
}
