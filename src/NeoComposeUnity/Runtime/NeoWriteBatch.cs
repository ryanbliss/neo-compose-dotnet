// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;

namespace NeoCompose.Runtime
{
    /// <summary>
    /// NeoScript collection mutations staged into one plan. A list grows in
    /// a buffer its row takes once, when the batch is prepared, and the
    /// entries mutations release are staged then too: a row is an exact
    /// array, so writing it per mutation would make N mutations cost N².
    /// The client holds one open across a NeoScript execution
    /// (<see cref="NeoClient.ScriptWriteBatch"/>); a mutation outside one
    /// prepares and commits its own.
    /// </summary>
    internal sealed class NeoWriteBatch
    {
        private readonly bool held;
        // Partial publication replaces the row stamp. A collection stays
        // pending across those publications and takes precedence on its node.
        private long stamp;
        private readonly long collectionStamp;
        // By store: a Session copy of a released Save entry keeps its ids.
        private readonly Dictionary<(NeoValueOwnership ownership, string id), PendingCollection> collections = new();
        private List<(NeoValueOwnership ownership, string id, Member? member, string parentId, bool tombstone)>? releases;
        // The entries pending collections gained, by the collection that
        // gained them, or released (null). Their rows don't hold that
        // membership until the batch is prepared.
        private Dictionary<(NeoValueOwnership ownership, string id), (string? parent, object? removal)>? entries;
        // The rows the plan stages since it last handed them off. A read of
        // one of these or of a pending collection must commit first.
        private HashSet<string>? staged;
        // Cold ids have no node to stamp. A world update stages hundreds
        // of rows, enough to saturate one word. Split them across 32 words.
        // Only the active batch uses the client's scratch space. Collisions
        // and discarded edits cost an exact check, never a false hit.
        internal const int Words = 32;
        internal ulong[]? pendingIds;

        private static int Bucket(string id, out ulong mask)
        {
            // Generated ids vary at the tail. A common suffix costs more
            // exact lookups, without changing which rows the batch sees.
            uint sampled = id.Length < 4 ? (uint)id.Length
                : (uint)(id[0] + (id[^3] << 6) + (id[^2] << 12) + (id[^1] << 18));
            uint hash = unchecked(sampled * 2654435761u);
            mask = (1UL << (int)(hash >> 26)) | (1UL << (int)(hash >> 20));
            return (int)(hash >> 15) & (Words - 1);
        }

        private void Include(string id, int start)
        {
            if (pendingIds != null)
            {
                int index = Bucket(id, out ulong mask);
                pendingIds[start + index] |= mask;
            }
        }

        private bool MayContain(string id)
        {
            if (pendingIds == null)
                return true;
            int index = Bucket(id, out ulong mask);
            return ((pendingIds[index] | pendingIds[Words + index]) & mask) == mask;
        }

        private void ResetRowMarks()
        {
            stamp = plan.Client.NextBatchStamp();
            if (pendingIds != null)
                Array.Clear(pendingIds, 0, Words);
        }

        private int staging;
        private List<string>? stagedDuringMutation;
        // Values inserted during this held batch are not row aliases until the
        // whole owning graph commits. Reusing one must publish that graph first.
        private Dictionary<object, Attachment>? pendingAttachments;
        private Dictionary<(NeoValueOwnership ownership, string id), Attachment>? attachmentsByRow;
        private List<Action>? collectionRollbacks;
        private List<object>? attachmentJournal;
        private List<Action>? attachmentCallbacks;
        private List<Action>? requiredPublicationCallbacks;
        private Dictionary<NeoScriptAllocationTracker, NeoScriptAllocationTracker.DeferredCompletion>? deferredCompletions;
        private Dictionary<string, NeoScriptAllocationTracker>? retainedRootOwners;

        internal void RegisterRetainedRoot(string id, Member member, NeoScriptAllocationTracker tracker)
        {
            tracker.RegisterSessionRoot(Plan.Client, id, member);
            (retainedRootOwners ??= new(StringComparer.Ordinal)).Add(id, tracker);
        }

        internal void PreserveRetainedAlias(NeoScriptObject value, NSGetterEvaluator.Context context) =>
            context.allocationTracker.MarkEscaped(value, context, retainedRootOwners);

        private int publicationDrainState;
        private int completionState;
        private bool publicationHookRegistered;
        private Exception? completionFailure;

        internal void AfterPublication(Action callback) =>
            (requiredPublicationCallbacks ??= new()).Add(callback);

        internal NeoScriptAllocationTracker.DeferredCompletion DeferCompletion(
            NeoScriptAllocationTracker tracker, NSGetterEvaluator.Context context)
        {
            if (completionState != 0)
                throw new InvalidOperationException("Cannot defer an execution to a completed write batch.");
            if ((deferredCompletions ??= new()).TryGetValue(tracker, out var completion))
                return completion;
            completion = new NeoScriptAllocationTracker.DeferredCompletion(tracker, context);
            deferredCompletions.Add(tracker, completion);
            return completion;
        }

        internal void RegisterPublicationHook()
        {
            if (publicationHookRegistered)
                return;
            publicationHookRegistered = true;
            Plan.AfterCommit(DrainRequiredPublication);
        }

        private void RecordCompletionFailure(Exception error) => completionFailure ??= error;

        private void DrainRequiredPublication()
        {
            if (publicationDrainState != 0)
                return;
            publicationDrainState = 1;
            var callbacks = requiredPublicationCallbacks;
            requiredPublicationCallbacks = null;
            try
            {
                if (callbacks is not null)
                    foreach (Action callback in callbacks)
                        try
                        {
                            callback();
                        }
                        catch (Exception error) { RecordCompletionFailure(error); }
            }
            finally { publicationDrainState = 2; }
            if (completionFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(completionFailure).Throw();
        }

        internal void FinishCommit(Exception? failure, bool published)
        {
            if (failure is not null)
                RecordCompletionFailure(failure);
            // A reentrant completion cannot overtake the detached remap queue.
            if (completionState != 0 || publicationDrainState == 1)
                return;
            completionState = 1;
            try
            {
                if (published)
                {
                    try
                    {
                        DrainRequiredPublication();
                    }
                    catch (Exception error) { RecordCompletionFailure(error); }
                    try
                    {
                        CompleteAttachments();
                    }
                    catch (Exception error) { RecordCompletionFailure(error); }
                }
                else
                {
                    NSGetterEvaluator.DiscardStoredEquality(Plan.Client);
                    Plan.LocalSelections?.Discard();
                    requiredPublicationCallbacks = null;
                    publicationDrainState = 2;
                    DiscardAttachments();
                }
                var completions = deferredCompletions;
                deferredCompletions = null;
                if (completions is not null)
                {
                    // All remaps are visible before any caller's roots can be
                    // reclaimed. A different caller may have returned an alias.
                    foreach (var completion in completions.Values)
                        try
                        {
                            completion.PreserveReturns(retainedRootOwners);
                        }
                        catch (Exception error) { RecordCompletionFailure(error); }
                    foreach (var completion in completions.Values)
                        try
                        {
                            completion.Complete();
                        }
                        catch (Exception error) { RecordCompletionFailure(error); }
                }
            }
            finally
            {
                retainedRootOwners = null;
                completionState = 2;
            }
            if (completionFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(completionFailure).Throw();
        }

        internal bool HasPendingAttachment(object value) => pendingAttachments?.ContainsKey(NSGetterEvaluator.SequenceCollectionIdentity(value)) == true;

        internal bool HasCurrentCollectionAttachment(object value, NSGetterEvaluator.Context context) =>
            CurrentCollectionAttachment(value, context) is not null;

        internal Attachment? CurrentCollectionAttachment(object value, NSGetterEvaluator.Context context) =>
            pendingAttachments?.TryGetValue(NSGetterEvaluator.SequenceCollectionIdentity(value), out var attachment) == true
                && CurrentAttachment(attachment) && !RemovesAlias(value, context) ? attachment : null;


        internal bool RemovesAlias(object value, NSGetterEvaluator.Context context)
        {
            if (releases is null || releases.Count == 0)
                return false;
            string? id = null;
            NeoValueOwnership ownership = NeoValueOwnership.Session;
            if (pendingAttachments?.TryGetValue(NSGetterEvaluator.SequenceCollectionIdentity(value), out var attachment) == true && attachment.Row is { } inserted)
            {
                id = inserted.id;
                ownership = attachment.Ownership;
            }
            else if (context.TryRowReference(value, out var reference))
            {
                // Class handles retain the existing pending move path. The
                // barrier protects extraction from removed collection payloads,
                // and a value whose release moves it back to Session.
                if ((reference.classId is not null || reference.member is ClassMember)
                    && !(reference.ownership == Plan.Client.PersistedOwnership && Plan.Client.IsSharedValue(reference.valueId)))
                    return false;
                id = reference.valueId;
                ownership = reference.ownership;
            }
            if (id is null)
                return false;
            return RemovesReference(ownership, id);
        }

        internal bool RemovesReference(NeoValueOwnership ownership, string id)
        {
            if (releases is null || releases.Count == 0)
                return false;
            var visited = new HashSet<(NeoValueOwnership, string)>();
            staging++;
            try
            {
                using (Plan.Client.ReadCandidate(Plan))
                    while (visited.Add((ownership, id)))
                    {
                        if (TryGetEntryParent(ownership, id, out string? pendingParent))
                        {
                            if (pendingParent is null)
                                return true;
                            id = pendingParent;
                        }
                        else if (Plan.Client.TryFindOwnedParent(ownership, id, out string? parent, out var parentOwnership)
                            || Plan.Client.TryFindRemovalParent(this, ownership, id, out parent, out parentOwnership))
                        {
                            id = parent;
                            ownership = parentOwnership;
                        }
                        else
                            break;
                    }
                return false;
            }
            finally { staging--; }
        }


        // A released aggregate loses its placement before its descendants do.
        // Keep only this batch's exact validated row contract for the removal walk.
        internal sealed class RemovalContext
        {
            private readonly MemberValue row;
            private readonly NeoValueNode.RetainedRootContract contract;
            // The batch's overlay view, where a moved owner may be staged.
            private readonly Func<string, MemberValueBase?> lookup;

            internal RemovalContext(NeoWritePlan plan, NeoValueOwnership ownership, MemberValue row, Member member)
            {
                this.row = row;
                lookup = id => plan.Resolve(ownership, id);
                contract = new NeoValueNode.RetainedRootContract(member, plan.Client.SchemaResolution, row, lookup);
            }

            internal Member? Resolve(NeoClient client, MemberValue current)
            {
                if (!ReferenceEquals(row, current) || current.IsRemoved)
                    return null;
                if (!ReferenceEquals(contract.schema, client.SchemaResolution) || !contract.MatchesType(current, lookup))
                    throw new InvalidOperationException("A pending removal no longer has its validated schema contract.");
                return contract.member switch
                {
                    ListMember when current is ArrayMemberValue => contract.member,
                    DictionaryMember when current is ObjectMemberValue { constructorArgs: null } => contract.member,
                    _ => null,
                };
            }
        }

        internal Member? RemovalMember(NeoValueOwnership ownership, string id, MemberValue row)
        {
            if (!ReferenceEquals(Plan.Resolve(ownership, id), row))
                return null;
            if (entries?.TryGetValue((ownership, id), out var entry) == true)
                return entry.removal switch
                {
                    RemovalContext context => context.Resolve(Plan.Client, row),
                    TupleMember tuple when row is ArrayMemberValue => tuple,
                    ObjectMember box when row.valueType is not null => box,
                    _ => null,
                };
            return AttachmentForRow(ownership, id)?.Removal?.Resolve(Plan.Client, row);
        }

        internal void TrackAttachment(object value, Action? completed = null, bool movesRow = false)
        {
            value = NSGetterEvaluator.SequenceCollectionIdentity(value);
            if ((pendingAttachments ??= new(NSGetterEvaluator.ReferenceEqualityComparer.Instance)).TryAdd(value, movesRow ? Attachment.MovedRow : new Attachment()))
                (attachmentJournal ??= new()).Add(value);
            if (completed is not null)
                (attachmentCallbacks ??= new()).Add(completed);
        }

        internal sealed class Attachment
        {
            /// <summary>A stored collection moved to another owner. Committing the staged rows settles it.</summary>
            internal static readonly Attachment MovedRow = new();
            internal object Value = null!;
            /// <summary>Its key in <see cref="pendingAttachments"/>.</summary>
            internal object Identity = null!;
            internal NSGetterEvaluator.Context Context = null!;
            internal MemberValue? Row;
            internal Member? Member;
            internal RemovalContext? Removal;
            internal NeoValueOwnership Ownership;
        }

        internal void TrackCollectionAttachment(object value, MemberValue row, Member member,
            NeoValueOwnership ownership, NSGetterEvaluator.Context context, Action<NeoValueOwnership> completed, object alias)
        {
            object identity = NSGetterEvaluator.SequenceCollectionIdentity(alias);
            var attachment = new Attachment
            {
                Identity = identity,
                Row = row,
                Member = member,
                Ownership = ownership,
                Value = value,
                Context = context,
                Removal = member is ListMember or DictionaryMember ? new RemovalContext(Plan, ownership, row, member) : null
            };
            object? replaced = LetGoOfRow(ownership, row.id, attachment)?.Identity;
            if (!(pendingAttachments ??= new(NSGetterEvaluator.ReferenceEqualityComparer.Instance)).TryAdd(identity, attachment))
                throw new NSGetterRuntimeError("Collection is already owned by another entry.");
            // Undoing the replacement also undoes a value that replaces itself.
            if (!ReferenceEquals(replaced, identity))
                (attachmentJournal ??= new()).Add(identity);
            (attachmentsByRow ??= new()).Add((ownership, row.id), attachment);
            (attachmentCallbacks ??= new()).Add(() =>
            {
                if (CurrentAttachment(attachment))
                    completed(attachment.Ownership);
            });
        }

        /// <summary>
        /// Takes a staged row <paramref name="next"/> rewrites from the value stored there before, which
        /// can then be stored again. Returns that value's attachment.
        /// </summary>
        private Attachment? LetGoOfRow(NeoValueOwnership ownership, string id, Attachment? next)
        {
            if (attachmentsByRow is null || !attachmentsByRow.Remove((ownership, id), out var replaced))
                return null;
            MemberValue row = replaced.Row!;
            replaced.Row = null;
            pendingAttachments!.Remove(replaced.Identity);
            OnRollback(() =>
            {
                if (next is not null)
                    next.Row = null;
                replaced.Row = row;
                attachmentsByRow[(ownership, id)] = replaced;
                pendingAttachments[replaced.Identity] = replaced;
            });
            return replaced;
        }

        /// <summary>Takes a row a staged write replaced from the value this batch stored there, unless the write stored its own.</summary>
        internal void LetGo(Attachment replaced)
        {
            if (replaced.Row is { } row)
                LetGoOfRow(replaced.Ownership, row.id, null);
        }

        /// <summary>Points the value a write attached at a row's id at the row the write stores there.</summary>
        internal void SetAttachedRow(NeoValueOwnership ownership, object value, MemberValue row)
        {
            if (AttachmentForRow(ownership, row.id) is not { } attachment || !ReferenceEquals(attachment.Value, value))
                return;
            attachment.Row = row;
            if (attachment.Removal is not null)
                attachment.Removal = new RemovalContext(Plan, ownership, row, attachment.Member!);
        }

        // Session rows of the collections this batch's writes let go. A box can take one once it commits.
        private HashSet<string>? letGoCollections;

        internal void NoteLetGoCollection(string id) => (letGoCollections ??= new(StringComparer.Ordinal)).Add(id);

        /// <summary>Settles the let go collections in <paramref name="contents"/>. Returns whether it held any, whose rows must commit.</summary>
        internal bool SettleLetGoCollections(object? contents, NSGetterEvaluator.Context context)
        {
            if (contents is NeoBox nested)
                contents = nested.Payload;
            if (letGoCollections is not { Count: > 0 }
                || contents is not (RuntimeTuple or object?[] or RuntimeSet or IDictionary<string, object?>))
                return false;
            if (context.TryRowReference(contents, out var reference))
            {
                if (!letGoCollections.Contains(reference.valueId))
                    return false;
                if (HasPendingAttachment(contents))
                    SettleMovedRow(contents);
                return true;
            }
            IEnumerable<object?>? entries = contents switch
            {
                RuntimeTuple tuple => tuple,
                object?[] list => list,
                RuntimeDictionary dictionary => dictionary.Values,
                _ => null,
            };
            bool held = false;
            if (entries is not null)
                foreach (object? entry in entries)
                    held |= SettleLetGoCollections(entry, context);
            return held;
        }

        /// <summary>
        /// Binds the local this batch attached at a row a staged write removes or moves, as its
        /// commit would have, so it keeps what the row held and can be stored again.
        /// </summary>
        internal void BindRemoved(NeoValueOwnership ownership, string id, NSGetterEvaluator.Context context)
        {
            if (AttachmentForRow(ownership, id) is { } attachment
                && ReferenceEquals(attachment.Context.rowReverseIndex, context.rowReverseIndex))
            {
                LetGo(attachment);
                NeoGeneratedTypesSupport.CollectionInsertion.BindAliases(attachment.Value, attachment.Member!, id, ownership, context);
            }
        }

        /// <summary>Points the locals this batch attached at rows a staged write moved to another store.</summary>
        internal void MoveAttachments(IEnumerable<string> movedIds, NeoValueOwnership from, NeoValueOwnership to)
        {
            if (attachmentsByRow is not { Count: > 0 })
                return;
            foreach (string id in movedIds)
            {
                if (!attachmentsByRow.Remove((from, id), out var attachment))
                    continue;
                var (held, removal) = (attachment.Row, attachment.Removal);
                MemberValue row = Plan.Resolve(to, id)!;
                Place(attachment, row, to, removal is null ? null : new RemovalContext(Plan, to, row, attachment.Member!));
                if (staging != 0)
                    (collectionRollbacks ??= new()).Add(() =>
                    {
                        attachmentsByRow.Remove((to, id));
                        Place(attachment, held!, from, removal);
                    });
            }

            void Place(Attachment attachment, MemberValue row, NeoValueOwnership ownership, RemovalContext? removal)
            {
                attachment.Row = row;
                attachment.Ownership = ownership;
                attachment.Removal = removal;
                attachmentsByRow.Add((ownership, row.id), attachment);
            }
        }

        /// <summary>
        /// Whether <paramref name="value"/> is a moved collection, which
        /// committing the staged rows settles. It is no longer pending then.
        /// </summary>
        internal bool SettleMovedRow(object value)
        {
            object identity = NSGetterEvaluator.SequenceCollectionIdentity(value);
            return pendingAttachments!.TryGetValue(identity, out var attachment)
                && ReferenceEquals(attachment, Attachment.MovedRow)
                && pendingAttachments.Remove(identity);
        }

        // Two copies of one fresh local collection have distinct stored rows.
        // Pending reads and the after-commit callback must not attach the local to either one.
        internal void DiscardCopiedCollectionAlias(object identity)
        {
            if (pendingAttachments is null || !pendingAttachments.Remove(identity, out var attachment) || attachment.Row is not { } row)
                return;
            attachmentsByRow!.Remove((attachment.Ownership, row.id));
            attachment.Row = null;
        }

        internal Attachment? AttachmentForRow(NeoValueOwnership ownership, string id) =>
            attachmentsByRow is not null && attachmentsByRow.TryGetValue((ownership, id), out var attachment) ? attachment : null;

        private bool CurrentAttachment(Attachment attachment) => attachment.Row is { } row
            && (!TryGetEntryParent(attachment.Ownership, row.id, out string? parent) || parent is not null)
            && (ReferenceEquals(Plan.Resolve(attachment.Ownership, row.id), row)
                || Collection(attachment.Ownership, row.id) is { } pending
                    && ReferenceEquals(Plan.Resolve(attachment.Ownership, row.id), pending.Row));

        internal PendingCollection? PendingAttachment(object? value, NSGetterEvaluator.Context context)
        {
            if (value is null || pendingAttachments is null
                || !pendingAttachments.TryGetValue(NSGetterEvaluator.SequenceCollectionIdentity(value), out var attachment)
                || !CurrentAttachment(attachment))
                return null;
            if (Collection(attachment.Ownership, attachment.Row!.id) is { } existing)
            {
                existing.Touch(context);
                return existing;
            }
            PendingCollection? pending = null;
            // Like a mutation, resolving a staged child's parent must read the
            // candidate without recursively committing its owning collection.
            Stage(_ =>
            {
                pending = attachment.Member switch
                {
                    ListMember => List(attachment.Ownership, attachment.Row.id, context, value),
                    DictionaryMember => Dictionary(attachment.Ownership, attachment.Row.id, context, value),
                    _ => throw new InvalidOperationException("An attachment view must be an owned collection."),
                };
                ResolveMembers(pending, attachment.Member);
            });
            return pending;
        }

        internal void CompleteAttachments()
        {
            Exception? failure = null;
            var callbacks = attachmentCallbacks;
            attachmentCallbacks = null;
            try
            {
                if (callbacks is not null)
                    foreach (Action callback in callbacks)
                        try
                        {
                            callback();
                        }
                        catch (Exception error) { failure ??= error; }
            }
            finally { DiscardAttachments(); }
            if (failure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }

        internal void DiscardAttachments()
        {
            pendingAttachments?.Clear();
            attachmentsByRow?.Clear();
            attachmentJournal?.Clear();
            attachmentCallbacks?.Clear();
        }


        internal NeoWriteBatch(NeoWritePlan plan, bool held)
        {
            this.plan = plan;
            this.held = held;
            if (held)
            {
                staged = new HashSet<string>(StringComparer.Ordinal);
                stamp = plan.Client.NextBatchStamp();
                collectionStamp = plan.Client.NextBatchStamp();
                plan.HeldBy = this;
            }
        }

        /// <summary>
        /// The plan mutations stage into. A held batch hands its rows off
        /// (<see cref="TakeRows"/>) and stages on into a fresh one.
        /// </summary>
        internal NeoWritePlan Plan
        {
            get
            {
                reusableLeaves = false;
                planRead = true;
                if (leaves is { Count: > 0 })
                    StageHeldLeaves();
                return plan;
            }
        }

        private NeoWritePlan plan;
        // Whether anything has read the plan since the batch began staging
        // into it. Until then it holds nothing, and leaf writes stay out of
        // it (HoldLeaf). A short run can read its own rows without creating
        // the plan's indexes or publishing a change.
        private bool planRead;

        // Only a batch that never exposed a plan may serve another call.
        // TakeLeaves already cleared its ids and rotated its row stamp.
        private bool reusableLeaves = true;

        // Rows can publish separately. A placement needs the whole plan
        // and its collections. Only the collection set survives TakeRows.
        private NeoClient.GridSet rowGrids;
        private NeoClient.GridSet collectionGrids;
        private NeoClient.GridSet placements;
        private List<HeldLeaf>? leaves;
        // A longer run stages into the plan, which finds a row by its id.
        private const int MaxHeldLeaves = 8;

        internal bool CanParkLeaves => reusableLeaves && OnlyLeaves && leaves is { Count: 0 };

        internal void ResumeLeaves()
        {
            plan.Rebase();
            collectionGrids = default;
        }

        internal readonly struct HeldLeaf
        {
            internal readonly NeoValueOwnership Ownership;
            internal readonly MemberValue Row;
            internal readonly string? ChangedField;
            internal readonly bool Component;

            internal HeldLeaf(NeoValueOwnership ownership, MemberValue row, string? changedField, bool component = false)
            {
                Component = component;
                Ownership = ownership;
                Row = row;
                ChangedField = changedField;
            }
        }

        /// <summary>The leaves held outside the plan, which commit without it (<see cref="NeoClient.TryCommitHeldLeaves"/>).</summary>
        internal List<HeldLeaf>? HeldLeaves => leaves;

        internal bool OnlyLeaves => !planRead && !HasCollections && !HasReleases && !HasAttachments
            && requiredPublicationCallbacks == null && deferredCompletions == null;

        /// <summary>
        /// Stages a leaf <see cref="NeoClient.CanWriteLeaf"/> admitted, as
        /// <see cref="NeoWritePlan.SetLeaf"/> does. It joins the plan, in
        /// order, the first time anything reads the plan.
        /// </summary>
        internal void HoldLeaf(NeoValueOwnership ownership, MemberValue row, string? changedField, bool component = false)
        {
            // Replacing a held row consumes no slot, even at capacity.
            int index = !planRead && leaves is { Count: > 0 } && MayContain(row.id)
                ? HeldIndex(ownership, row.id) : -1;
            if (planRead || plan.Client.SetRemovals is not null || index < 0 && leaves is { Count: MaxHeldLeaves })
            {
                Plan.SetLeaf(ownership, row, changedField, NeoWritePlan.LeafStage.Script);
                return;
            }
            NSGetterEvaluator.InvalidateStoredEquality(plan.Client, ownership, row.id, row);
            if (index >= 0)
            {
                // The row is already marked, but a getter could have read the previous edit.
                plan.Client.InvalidateGetterMemoForRow(row.id);
                leaves![index] = new HeldLeaf(ownership, row, changedField, component && leaves[index].Component);
                return;
            }
            Touch(row.id);
            (leaves ??= new List<HeldLeaf>()).Add(new HeldLeaf(ownership, row, changedField, component));
        }

        private int HeldIndex(NeoValueOwnership ownership, string id)
        {
            if (leaves != null)
                for (int i = 0; i < leaves.Count; i++)
                    if (leaves[i].Ownership == ownership && leaves[i].Row.id == id)
                        return i;
            return -1;
        }

        // Leaf replacements keep the id, type and containment edges. Only
        // those rows can be read independently of validation and adoption.
        internal MemberValue? Leaf(NeoValueOwnership ownership, string id)
        {
            if (planRead)
                return plan.StagesOnlyLeaves ? plan.Rows.GetValueOrDefault((ownership, id)) : MixedLeaf(ownership, id);
            int index = HeldIndex(ownership, id);
            return index >= 0 ? leaves![index].Row : null;
        }

        // Transfers can change the owning store, and placement validation can read the pending leaf.
        private bool CanReadMixedLeaf => !HasReleases && !HasAttachments && !HasPlacement;

        private MemberValue? MixedLeaf(NeoValueOwnership owner, string id)
        {
            if (!CanReadMixedLeaf)
                return null;
            var rows = plan.Rows;
            var key = (owner, id);
            if (!rows.TryGetValue(key, out var value) || value == null || !plan.Options(key).VisibleLeaf)
                return null;
            if (owner != NeoValueOwnership.Session && rows.ContainsKey((NeoValueOwnership.Session, id))
                || owner != NeoValueOwnership.Save && rows.ContainsKey((NeoValueOwnership.Save, id))
                || owner != NeoValueOwnership.User && rows.ContainsKey((NeoValueOwnership.User, id)))
                return null;
            return value;
        }

        private MemberValue? MixedLeaf(string id, NeoValueNode? overlay)
        {
            if (!CanReadMixedLeaf)
                return null;
            var rows = plan.Rows;
            bool session = rows.TryGetValue((NeoValueOwnership.Session, id), out var transient);
            bool save = rows.TryGetValue((NeoValueOwnership.Save, id), out var persisted);
            bool user = rows.TryGetValue((NeoValueOwnership.User, id), out var profile);
            if (session && save || user && (session || save))
                return null;
            var row = transient ?? persisted ?? profile;
            if (row == null)
                return null;
            var store = session ? NeoValueOwnership.Session : save ? NeoValueOwnership.Save : NeoValueOwnership.User;
            if (!session && overlay?.session != null || user && overlay?.save != null)
                return null;
            return plan.Options((store, id)).VisibleLeaf ? row : null;
        }

        // A committed shadow takes precedence over a lower store's edit.
        internal MemberValue? OverlayLeaf(string id, NeoValueNode? node)
        {
            if (planRead && !plan.StagesOnlyLeaves)
                return MixedLeaf(id, node);
            var session = Leaf(NeoValueOwnership.Session, id);
            if (session != null || node?.session != null)
                return session;
            var save = Leaf(NeoValueOwnership.Save, id);
            return save != null || node?.save != null ? save : Leaf(NeoValueOwnership.User, id);
        }

        // The first component edit ruled out geometry. No owner edge can
        // have changed in a leaf-only batch at the same committed revision.
        internal bool AdmittedComponent(NeoValueOwnership ownership, string id)
        {
            if (!OnlyLeaves || plan.BaseRevision != plan.Client.WriteRevision)
                return false;
            int index = HeldIndex(ownership, id);
            return index >= 0 && leaves![index].Component;
        }

        internal bool SuppliesLeaf(MemberValue row)
        {
            if (planRead)
            {
                if (!plan.StagesOnlyLeaves)
                    return ReferenceEquals(MixedLeaf(row.id, null), row);
                return ReferenceEquals(plan.Rows.GetValueOrDefault((NeoValueOwnership.Save, row.id)), row)
                    || ReferenceEquals(plan.Rows.GetValueOrDefault((NeoValueOwnership.Session, row.id)), row)
                    || ReferenceEquals(plan.Rows.GetValueOrDefault((NeoValueOwnership.User, row.id)), row);
            }
            if (leaves != null)
                foreach (var leaf in leaves)
                    if (ReferenceEquals(leaf.Row, row))
                        return true;
            return false;
        }

        internal bool AffectsGrid => !rowGrids.Empty || !collectionGrids.Empty || HasPlacement;
        internal bool HasPlacement => !placements.Empty;

        internal void Placed()
        {
            if ((plan.PlacementGridId ?? plan.ObjectInsertion?.gridId) is { } id)
                placements = placements.With(id);
        }

        internal bool ChangesOwnership => HasCollections || HasReleases || HasAttachments || planRead && !plan.StagesOnlyLeaves;

        internal void ObserveContainer(string? id)
        {
            if (id != null && ReferenceEquals(this, plan.Client.PendingScriptWrites))
                collectionGrids = plan.Client.IncludeGridInputs(collectionGrids, id);
        }

        private void StageHeldLeaves()
        {
            // Detached first: staging a row must not ask for this again.
            List<HeldLeaf> held = leaves!;
            leaves = null;
            foreach (HeldLeaf leaf in held)
                plan.SetLeaf(leaf.Ownership, leaf.Row, leaf.ChangedField, NeoWritePlan.LeafStage.Held);
            held.Clear();
            leaves = held;
        }

        /// <summary>Hands off <see cref="HeldLeaves"/> as <see cref="TakeRows"/> hands off the plan.</summary>
        internal void TakeLeaves()
        {
            leaves = null;
            staged!.Clear();
            ResetRowMarks();
            rowGrids = default;
        }

        /// <summary>Keeps a committed <see cref="TakeLeaves"/> list for the next leaves.</summary>
        internal void ReturnLeaves(List<HeldLeaf> committed)
        {
            committed.Clear();
            leaves ??= committed;
        }

        internal bool IsStaging => staging != 0;

        internal bool HasCollections => collections.Count != 0;
        internal bool HasReleases => releases is { Count: > 0 };
        internal bool HasSavedMoves => plan.HasSavedMoves;
        internal bool HasAttachments => pendingAttachments is { Count: > 0 };

        /// <summary>Whether the grid's built layer indexes read a pending collection.</summary>
        internal bool NeedsCollections(string? gridId) =>
            gridId == null ? !collectionGrids.Empty : collectionGrids.Contains(gridId);

        internal void ObserveNewGridInput(string id, NeoTileGridLookupCache grid)
        {
            if (!MayContain(id))
                return;
            string gridId = grid.Primitive.GridValueId;
            if (HasCollection(id))
                collectionGrids = collectionGrids.With(gridId);
            if (staged!.Contains(id))
                rowGrids = rowGrids.With(gridId);
        }

        internal bool Affects(string gridId) =>
            placements.Contains(gridId) || rowGrids.Contains(gridId) || collectionGrids.Contains(gridId);

        /// <summary>Runs <paramref name="undo"/> if the mutation being staged throws.</summary>
        internal void OnRollback(Action undo)
        {
            if (staging != 0)
                (collectionRollbacks ??= new()).Add(undo);
        }

        /// <summary>Runs one mutation. One that throws leaves the batch as it was.</summary>
        internal void Stage(Action<NeoWriteBatch> mutate)
        {
            NeoWritePlan.Checkpoint checkpoint = Plan.Open();
            int touchedCount = stagedDuringMutation?.Count ?? 0;
            var priorRows = rowGrids;
            var priorCollections = collectionGrids;
            var priorPlacements = placements;
            int attachmentCount = attachmentJournal?.Count ?? 0;
            int callbackCount = attachmentCallbacks?.Count ?? 0;
            int collectionCount = collectionRollbacks?.Count ?? 0;
            int releaseCount = releases?.Count ?? 0;
            staging++;
            try
            {
                using (Plan.Client.ReadCandidate(Plan))
                    mutate(this);
            }
            catch
            {
                Plan.Rollback(checkpoint);
                if (stagedDuringMutation != null)
                {
                    // A retry must register these rows as new grid inputs.
                    for (int i = touchedCount; i < stagedDuringMutation.Count; i++)
                    {
                        string id = stagedDuringMutation[i];
                        staged!.Remove(id);
                        if (plan.Client.ExistingValueNode(id) is { } node && node.pendingBatch == stamp)
                            node.pendingBatch = 0;
                    }
                    stagedDuringMutation.RemoveRange(touchedCount, stagedDuringMutation.Count - touchedCount);
                }
                rowGrids = priorRows;
                collectionGrids = priorCollections;
                placements = priorPlacements;
                if (releases is not null && releases.Count > releaseCount)
                    releases.RemoveRange(releaseCount, releases.Count - releaseCount);
                if (collectionRollbacks is not null)
                {
                    for (int i = collectionRollbacks.Count - 1; i >= collectionCount; i--)
                        collectionRollbacks[i]();
                    collectionRollbacks.RemoveRange(collectionCount, collectionRollbacks.Count - collectionCount);
                }
                if (attachmentJournal is not null)
                {
                    for (int i = attachmentJournal.Count - 1; i >= attachmentCount; i--)
                    {
                        object value = attachmentJournal[i];
                        if (pendingAttachments!.TryGetValue(value, out var attachment) && attachment.Row is { } row)
                            attachmentsByRow!.Remove((attachment.Ownership, row.id));
                        pendingAttachments.Remove(value);
                    }
                    attachmentJournal.RemoveRange(attachmentCount, attachmentJournal.Count - attachmentCount);
                }
                if (attachmentCallbacks is not null)
                    attachmentCallbacks.RemoveRange(callbackCount, attachmentCallbacks.Count - callbackCount);
                throw;
            }
            finally
            {
                staging--;
                if (staging == 0)
                {
                    stagedDuringMutation?.Clear();
                    collectionRollbacks?.Clear();
                }
            }
            Plan.Close();
        }

        /// <summary>
        /// Marks <paramref name="id"/> as something a read must commit first,
        /// and forgets the getters that read it: a memo hit reads nothing,
        /// so it can't commit the batch the way the reads it replaces would.
        /// </summary>
        internal bool Touch(string id)
        {
            bool added = staged!.Add(id);
            if (added)
            {
                if (staging != 0)
                    (stagedDuringMutation ??= new()).Add(id);
                Include(id, 0);
                MarkPending(id, collection: false);
                if (ReferenceEquals(this, plan.Client.PendingScriptWrites))
                    rowGrids = plan.Client.IncludeGridInputs(rowGrids, id);
            }
            plan.Client.InvalidateGetterMemoForRow(id);
            return added;
        }

        private void MarkPending(string id, bool collection)
        {
            if (ReferenceEquals(plan.Client.PendingScriptWrites, this) && plan.Client.ExistingValueNode(id) is { } node
                && node.pendingBatch != collectionStamp)
                node.pendingBatch = collection ? collectionStamp : stamp;
        }

        internal void BindNode(NeoValueNode node)
        {
            if (Touches(node.id))
                node.pendingBatch = HasCollection(node.id) ? collectionStamp : stamp;
        }

        internal bool Marked(NeoValueNode node) => held && (node.pendingBatch == stamp || node.pendingBatch == collectionStamp);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal bool Touches(string id, NeoValueNode? node)
        {
            if (node is not { live: true })
                return Touches(id);
            System.Diagnostics.Debug.Assert(node.id == id);
            return Marked(node);
        }

        internal bool Touches(string id) => MayContain(id) && ContainsPending(id);

        private bool ContainsPending(string id) => staged?.Contains(id) == true || HasCollection(id);

        internal bool MayContainCollection(string id)
        {
            if (pendingIds == null)
                return true;
            int index = Bucket(id, out ulong mask);
            return (pendingIds[Words + index] & mask) == mask;
        }

        /// <summary>Whether a writable store holds a pending collection at <paramref name="id"/>.</summary>
        internal bool HasCollection(string id) =>
            collections.Count != 0 && MayContainCollection(id)
            && (collections.ContainsKey((NeoValueOwnership.Save, id))
                || collections.ContainsKey((NeoValueOwnership.Session, id))
                || collections.ContainsKey((NeoValueOwnership.User, id)));

        /// <summary>
        /// The pending collection that owns entry <paramref name="id"/>, or
        /// null when one released it, if a pending collection changed it.
        /// </summary>
        internal bool TryGetEntryParent(NeoValueOwnership ownership, string id, out string? parentId)
        {
            if (entries?.TryGetValue((ownership, id), out var entry) == true)
            {
                parentId = entry.parent;
                return true;
            }
            parentId = null;
            return false;
        }

        /// <summary>
        /// <see cref="TryGetEntryParent(NeoValueOwnership, string, out string)"/>
        /// in any writable store: an authored row can be an entry of a
        /// writable collection, which records it under its own store.
        /// </summary>
        internal bool TryGetEntryParent(string id, out string? parentId)
        {
            parentId = null;
            return entries is not null
                && (TryGetEntryParent(NeoValueOwnership.Session, id, out parentId)
                    || TryGetEntryParent(NeoValueOwnership.Save, id, out parentId)
                    || TryGetEntryParent(NeoValueOwnership.User, id, out parentId));
        }

        /// <summary>The pending collection at <paramref name="id"/> in <paramref name="ownership"/>'s store.</summary>
        internal PendingCollection? Collection(NeoValueOwnership ownership, string id) =>
            collections.TryGetValue((ownership, id), out PendingCollection? collection) ? collection : null;

        private void Add(NeoValueOwnership ownership, string id, PendingCollection collection)
        {
            collections.Add((ownership, id), collection);
            Include(id, Words);
            if (staging != 0)
                (collectionRollbacks ??= new()).Add(() => Discard(ownership, id));
            if (held)
                MarkPending(id, collection: true);
            ObserveContainer(id);
        }

        /// <summary>The ids of the pending collections.</summary>
        internal IEnumerable<string> CollectionIds
        {
            get
            {
                foreach (var key in collections.Keys)
                    yield return key.id;
            }
        }

        /// <summary>The target a mutation of pending collection <paramref name="id"/> resolved to.</summary>
        internal object? Target(NeoValueOwnership ownership, string id) => Collection(ownership, id)?.Target;

        /// <summary>
        /// The row a graph walk copies for pending collection
        /// <paramref name="id"/>, whose mutations reach no plan row until the
        /// batch is prepared; null when it holds none.
        /// </summary>
        internal MemberValue? PendingRow(NeoValueOwnership ownership, string id)
        {
            if (!collections.TryGetValue((ownership, id), out PendingCollection? collection) || !collection.Changed)
                return null;
            (collection as PendingList)?.Snapshot();
            (collection as PendingDictionary)?.Snapshot();
            return collection.Row;
        }

        /// <summary>The <see cref="PendingRow(NeoValueOwnership, string)"/> of whichever store holds one.</summary>
        internal MemberValue? PendingRow(string id) =>
            HasCollection(id)
                ? PendingRow(NeoValueOwnership.Session, id) ?? PendingRow(NeoValueOwnership.Save, id) ?? PendingRow(NeoValueOwnership.User, id)
                : null;

        /// <summary>
        /// The pending collections' ids. One may hold an entry no committed
        /// row places yet, beside the one collection the entry last joined.
        /// </summary>
        internal void CollectPendingCollectionIds(HashSet<string> into)
        {
            foreach (var key in collections.Keys)
                into.Add(key.id);
        }

        /// <summary>Moves row <paramref name="id"/>'s pending membership and collection with the graph that owns it.</summary>
        internal void Rehome(string id, NeoValueOwnership from, NeoValueOwnership to)
        {
            if (entries is not null && entries.Remove((from, id), out var entry))
                entries[(to, id)] = (entry.parent, null);
            if (!collections.Remove((from, id), out PendingCollection? collection))
                return;
            collection.Ownership = to;
            // Its target mutates the store it left.
            collection.Target = null;
            collections[(to, id)] = collection;
        }

        /// <summary>Drops the release of entry <paramref name="id"/>, which another slot still holds.</summary>
        internal void ForgetRelease(NeoValueOwnership ownership, string id)
        {
            if (entries?.TryGetValue((ownership, id), out var release) != true || release.parent is not null)
                return;
            entries.Remove((ownership, id));
            OnRollback(() => entries[(ownership, id)] = release);
        }

        /// <summary>
        /// Drops pending collection <paramref name="id"/>, whose row a write
        /// replaces or removes: preparing the batch must not restage it.
        /// </summary>
        internal void Discard(NeoValueOwnership ownership, string id)
        {
            if (!collections.Remove((ownership, id)) || !held || !ReferenceEquals(plan.Client.PendingScriptWrites, this))
                return;
            if (plan.Client.ExistingValueNode(id) is { } node && !HasCollection(id))
                node.pendingBatch = staged!.Contains(id) ? stamp : 0;
        }

        /// <summary>
        /// Runs <paramref name="callback"/> once the mutation commits. A held
        /// batch commits later, so it runs now: the allocation tracker an
        /// execution exits must already see the parents its roots gained.
        /// </summary>
        internal void AfterCommit(Action callback)
        {
            if (held)
                callback();
            else
                Plan.AfterCommit(callback);
        }

        /// <summary>
        /// Hands off the rows staged so far, and stages on into a fresh plan;
        /// null when there are none. Collections stay pending: their rows
        /// cost the list's length to store, which only the full commit pays.
        /// </summary>
        internal NeoWritePlan? TakeRows()
        {
            NeoWritePlan taken = Plan;
            taken.LocalSelections?.Prepare();
            if (taken.Rows.Count == 0 && taken.Bindings.Count == 0 && taken.ListenerEntries?.Count is not > 0)
                return null;
            plan = new NeoWritePlan(taken.Client) { HeldBy = this };
            letGoCollections?.Clear();
            placements = default;
            planRead = false;
            rowGrids = default;
            staged = new HashSet<string>(StringComparer.Ordinal);
            ResetRowMarks();
            return taken;
        }

        // Opening a pending collection invalidates its readers. Only skip
        // that work for an existing writable row. Clearing an inherited
        // default must still pin it, and staged mutations own the latest count.
        internal bool CanSkipClear<T>(NeoValueOwnership ownership, string id) where T : MemberValue
        {
            if (plan.Client.SetRemovals is not null || Collection(ownership, id) is { Changed: true }
                || !Plan.TryGetWritable(ownership, id, out T? row)
                || row is not (ArrayMemberValue { value.Length: 0 } or ObjectMemberValue { value.Count: 0 }))
                return false;
            plan.Client.CheckRowWrite(ownership, row);
            return true;
        }

        private void TouchCollection(string id, PendingCollection collection, NSGetterEvaluator.Context ctx, object? target)
        {
            collection.Target ??= target;
            collection.Touch(ctx);
            // Collections already have an index and can outlive a partial
            // row commit. Duplicating them in staged also outlives rollback.
            if (held)
                plan.Client.InvalidateGetterMemoForRow(id);
        }

        internal PendingList List(NeoValueOwnership ownership, string id, NSGetterEvaluator.Context ctx, object? target)
        {
            if (!collections.TryGetValue((ownership, id), out PendingCollection? collection))
            {
                if (!Plan.TryGet(ownership, id, out ArrayMemberValue? row))
                    throw new NSGetterRuntimeError($"Missing list row '{id}'.");
                collection = new PendingList((ArrayMemberValue)Plan.Client.CloneRowForWrite(row!, sharesArrayEntries: true), ownership, target);
                Add(ownership, id, collection);
            }
            TouchCollection(id, collection, ctx, target);
            return (PendingList)collection;
        }

        internal PendingDictionary Dictionary(NeoValueOwnership ownership, string id, NSGetterEvaluator.Context ctx, object target)
        {
            if (!collections.TryGetValue((ownership, id), out PendingCollection? collection))
            {
                if (!Plan.TryGet(ownership, id, out ObjectMemberValue? row))
                    throw new NSGetterRuntimeError($"Missing dictionary row '{id}'.");
                row = (ObjectMemberValue)Plan.Client.CloneRowForWrite(row!);
                row.value ??= new Dictionary<string, string>();
                collection = new PendingDictionary(row, ownership, target);
                Add(ownership, id, collection);
            }
            TouchCollection(id, collection, ctx, target);
            return (PendingDictionary)collection;
        }

        /// <summary>
        /// Resolves <paramref name="collection"/>'s member and its entries'
        /// once. Inference reads committed rows, which must not commit the
        /// batch under the read that asked.
        /// </summary>
        internal void ResolveMembers(PendingCollection collection, Member? member = null)
        {
            if (collection.MembersResolved)
                return;
            staging++;
            try
            {
                NeoClient client = Plan.Client;
                if (member is null && !client.TryInferMemberForValueId(collection.Row.id, out member))
                    member = GainedEntryMember(collection);
                // A box holds the collection its type names.
                if (collection.Row.valueType is { } held)
                    member = client.TypeRules.Box(held).Member ?? member;
                collection.CollectionMember = member;
                if (member is ListMember or DictionaryMember)
                    collection.EntryMember = client.TryResolveCollectionEntryMember(member, collection.Row);
                collection.MembersResolved = true;
            }
            finally
            {
                staging--;
            }
        }

        internal void RemoveUnordered(NeoValueOwnership collectionOwnership, NeoValueOwnership entryOwnership,
            string listId, MemberValue row, ListMember member, Member entryMember, NSGetterEvaluator.Context ctx)
        {
            var list = List(collectionOwnership, listId, ctx, null);
            ResolveMembers(list, member);
            for (int i = 0; i < list.Count; i++)
                if (list[i] == row.id)
                {
                    list.RemoveAt(i, NeoTimestamp.Now());
                    break;
                }
            // Authored joined lists change membership through entry rows alone.
            // A constructor-derived container must be pinned as well so replay
            // retains the removal instead of rebuilding its default membership.
            if (Plan.Client.HasVirtualValue(listId))
                list.Changes(NeoTimestamp.Now());
            bool tombstone = Plan.Client.values.ContainsKey(row.id) || !Plan.TryGetWritable(entryOwnership, row.id, out _);
            var detached = Plan.Client.CloneRowForWrite(row);
            detached.containerId = null;
            Plan.Set(entryOwnership, detached);
            Release(entryOwnership, row.id, entryMember, listId, tombstone);
        }

        /// <summary>
        /// The member of a collection this batch added to another, which no
        /// committed row places yet: its parent collection's entry member.
        /// </summary>
        private Member? GainedEntryMember(PendingCollection collection)
        {
            if (entries is null
                || !entries.TryGetValue((collection.Ownership, collection.Row.id), out var entry)
                || entry.parent is not string parentId
                || !collections.TryGetValue((collection.Ownership, parentId), out PendingCollection? parent))
                return null;
            ResolveMembers(parent);
            if (parent.Row is ObjectMemberValue { value: { } pairs } && pairs.ContainsKey(collection.Row.id)
                && Plan.Client.TryResolveDictionaryKeyMember(parent.CollectionMember, parent.Row) is { } keyMember)
                return keyMember;
            return parent.EntryMember;
        }

        /// <summary>Releases an entry a collection dropped, once the batch is prepared.</summary>
        internal void Release(NeoValueOwnership ownership, string id, Member? member, string parentId, bool tombstone = false)
        {
            Plan.Client.CaptureListenerMove(Plan, ownership, ownership, id, member, parentId);
            ObserveContainer(parentId);
            (releases ??= new()).Add((ownership, id, member, parentId, tombstone));
            // A tuple or box can own collections an alias still names. Its
            // member alone finds them; only a collection's type can move.
            SetEntryParent(ownership, id, null, member is ListMember or DictionaryMember && Plan.Resolve(ownership, id) is { } row
                ? new RemovalContext(Plan, ownership, row, member) : member);
        }

        /// <summary>Records that collection <paramref name="parentId"/> gained entry <paramref name="id"/>.</summary>
        internal void Gain(NeoValueOwnership ownership, string id, string parentId) =>
            SetEntryParent(ownership, id, parentId);

        private void SetEntryParent(NeoValueOwnership ownership, string id, string? parentId, object? removal = null)
        {
            var key = (ownership, id);
            bool present = (entries ??= new()).TryGetValue(key, out var previous);
            if (staging != 0)
                (collectionRollbacks ??= new()).Add(() =>
                {
                    if (present)
                        entries[key] = previous;
                    else
                        entries.Remove(key);
                });
            ObserveContainer(parentId);
            entries[key] = (parentId, removal);
        }

        /// <summary>Stages every changed collection's row and the entries it released.</summary>
        internal void Prepare()
        {
            RegisterPublicationHook();
            foreach (var pair in collections)
            {
                PendingCollection collection = pair.Value;
                if (!collection.Changed)
                    continue;
                MemberValue row = collection.Row;
                if (collection is PendingList list)
                    list.Seal();
                else if (collection is PendingDictionary dictionary)
                    dictionary.Snapshot();
                row.updatedAt = collection.UpdatedAt;
                NeoValueOwnership ownership = collection.Ownership;
                Plan.Set(ownership, row);
                collection.ForEachContext(ctx => Plan.AfterCommit(() =>
                    NSGetterEvaluator.RefreshCachedRowAfterWrite(row, ctx, ownership)));
            }
            if (releases is null)
                return;
            foreach (NeoValueOwnership ownership in new[] { NeoValueOwnership.Session, NeoValueOwnership.Save, NeoValueOwnership.User })
            {
                List<(string id, Member? member)>? roots = null;
                foreach (var release in releases)
                    if (release.ownership == ownership
                        && !(TryGetEntryParent(ownership, release.id, out string? newParent) && newParent is not null))
                        (roots ??= new()).Add((release.id, release.member));
                if (roots is not null)
                {
                    var contexts = new Dictionary<object, NSGetterEvaluator.Context>();
                    var members = new Dictionary<string, Member?>(StringComparer.Ordinal);
                    foreach (var release in releases)
                    {
                        if (release.ownership != ownership)
                            continue;
                        members[release.id] = release.member;
                        Collection(ownership, release.parentId)?.ForEachContext(ctx =>
                        {
                            if (ctx is not null)
                                contexts[ctx.rowReverseIndex] = ctx;
                        });
                    }
                    Plan.Client.StageUnlinkedRemovals(Plan, ownership, roots, removed =>
                    {
                        foreach (string id in removed)
                            if (AttachmentForRow(ownership, id) is { } attachment)
                                contexts[attachment.Context.rowReverseIndex] = attachment.Context;
                        var removedIds = new HashSet<string>(removed, StringComparer.Ordinal);
                        var associations = new Dictionary<string, Dictionary<object, NSGetterEvaluator.Context>>(StringComparer.Ordinal);
                        void Associate(string id, NSGetterEvaluator.Context context)
                        {
                            if (!associations.TryGetValue(id, out var caches))
                                associations[id] = caches = new();
                            caches[context.rowReverseIndex] = context;
                        }
                        // Build the join before live-alias checks can prune dead
                        // weak entries from these existing participating indexes.
                        void AssociateAliases(NSGetterEvaluator.Context context)
                        {
                            foreach (var id in removedIds)
                                context.allocationTracker.IndexPlacement(context, id);
                            if (removedIds.Count <= context.rowAliases.Keys.Count)
                            {
                                foreach (string id in removedIds)
                                    if (context.rowAliases.Contains(new NSGetterEvaluator.RowKey(ownership, id)))
                                        Associate(id, context);
                            }
                            else
                            {
                                foreach (var key in context.rowAliases.Keys)
                                    if (key.ownership == ownership && removedIds.Contains(key.rowId))
                                        Associate(key.rowId, context);
                            }
                        }
                        foreach (var context in contexts.Values)
                            AssociateAliases(context);
                        foreach (string id in removed)
                            if (AttachmentForRow(ownership, id) is { } attachment)
                                Associate(id, attachment.Context);

                        // Reading a removed box can create the first handles for
                        // its entries. Revisit only the indexes that read one.
                        HashSet<NSGetterEvaluator.Context>? expanded = null;
                        List<Action>? refills = null;
                        foreach (var pair in associations)
                            if (Plan.Resolve(ownership, pair.Key) is { valueType: not null } boxed)
                                foreach (var context in pair.Value.Values)
                                    if (NSGetterEvaluator.PrepareRemovedBox(boxed, context, ownership, this) is { } refill)
                                    {
                                        (expanded ??= new()).Add(context);
                                        (refills ??= new()).Add(refill);
                                    }
                        if (expanded is not null)
                            foreach (var context in expanded)
                                AssociateAliases(context);
                        var retained = new Dictionary<(NeoValueOwnership scope, string id), string>();
                        // The existing removal walk is descendants first. Across
                        // all caches, retain a parent before any aliased child.
                        for (int index = removed.Count - 1; index >= 0; index--)
                            if (associations.TryGetValue(removed[index], out var caches))
                                foreach (var context in caches.Values)
                                    NSGetterEvaluator.RetainRemovedCollectionAlias(Plan, context, ownership,
                                        removed[index], members, retained, removedIds, this);
                        // A set keys a class entry by its row, which retention moves.
                        if (refills is not null)
                            foreach (var refill in refills)
                                AfterPublication(refill);
                    });
                }
            }
            if (releases is not null)
                foreach (var released in releases)
                {
                    if (!released.tombstone || !TryGetEntryParent(released.ownership, released.id, out string? owner) || owner is not null
                        || !Plan.Rows.TryGetValue((released.ownership, released.id), out var removed))
                        continue;
                    if (removed is null)
                        Plan.Set(released.ownership, new NullMemberValue
                        {
                            id = released.id,
                            mark = NeoValueMarks.Removed,
                            createdAt = NeoTimestamp.Now(),
                            updatedAt = NeoTimestamp.Now()
                        }, "mark");
                    // Something else still holds the row, such as an argument.
                    else if (!removed.IsRemoved && removed.containerId is null && Plan.Client.values.ContainsKey(released.id))
                    {
                        MemberValue unlinked = Plan.Client.CloneRowForWrite(removed);
                        unlinked.containerId = MemberValue.NoContainer;
                        Plan.Set(released.ownership, unlinked);
                    }
                }
        }

        /// <summary>Ordered dictionary mutations; materializes the wire map only at a read or commit.</summary>
        internal sealed class PendingDictionary : PendingCollection
        {
            // The writable copy starts dense. Assignment preserves key order
            // until a new key can reuse a removed slot. Only those insertions
            // need an explicit order, even when the source has many entries.
            private bool removed;
            private NeoScript.OrderedMap<string, string>? appended;
            private ObjectMemberValue DictionaryRow => (ObjectMemberValue)Row;

            internal PendingDictionary(ObjectMemberValue row, NeoValueOwnership ownership, object? target)
                : base(row, ownership, target) { }

            internal void Set(string key, string id, NeoTimestamp now)
            {
                var entries = DictionaryRow.value!;
                if (removed && !entries.ContainsKey(key))
                    (appended ??= new(StringComparer.Ordinal)).Add(key, key);
                entries[key] = id;
                Changes(now);
            }

            internal void Remove(string key, NeoTimestamp now)
            {
                if (DictionaryRow.value!.Remove(key))
                {
                    removed = true;
                    appended?.Remove(key);
                }
                Changes(now);
            }

            internal void Clear(NeoTimestamp now)
            {
                DictionaryRow.value!.Clear();
                appended = null;
                removed = false;
                Changes(now);
            }

            internal void Snapshot()
            {
                if (appended is not { Count: > 0 })
                    return;
                var current = DictionaryRow.value!;
                var entries = new Dictionary<string, string>(current.Count, StringComparer.Ordinal);
                foreach (var pair in current)
                    if (!appended.Contains(pair.Key))
                        entries.Add(pair.Key, pair.Value);
                foreach (string key in appended.Values)
                    entries.Add(key, current[key]);
                DictionaryRow.value = entries;
                appended = null;
                removed = false;
            }
        }

        /// <summary>A collection the batch mutates, and the contexts whose cached rows it refreshes.</summary>
        internal class PendingCollection
        {
            internal readonly MemberValue Row;
            internal NeoValueOwnership Ownership;
            internal object? Target;
            internal bool Changed;
            internal NeoTimestamp UpdatedAt;
            // Resolved on the first read that skips a commit (ResolveMembers).
            internal bool MembersResolved;
            internal Member? CollectionMember;
            internal Member? EntryMember;
            private NSGetterEvaluator.Context? context;
            private List<NSGetterEvaluator.Context>? moreContexts;

            internal PendingCollection(MemberValue row, NeoValueOwnership ownership, object? target)
            {
                Row = row;
                Ownership = ownership;
                Target = target;
            }

            internal void Changes(NeoTimestamp now)
            {
                Changed = true;
                UpdatedAt = now;
            }

            internal void Touch(NSGetterEvaluator.Context ctx)
            {
                if (context is null)
                    context = ctx;
                else if (!ReferenceEquals(context, ctx) && moreContexts?.Contains(ctx) != true)
                    (moreContexts ??= new()).Add(ctx);
            }

            internal void ForEachContext(Action<NSGetterEvaluator.Context> action)
            {
                action(context!);
                if (moreContexts is not null)
                    foreach (NSGetterEvaluator.Context ctx in moreContexts)
                        action(ctx);
            }
        }

        /// <summary>
        /// A list's entry ids in a buffer that grows by doubling. It starts
        /// on the committed row's array and copies before its first change.
        /// </summary>
        internal sealed class PendingList : PendingCollection
        {
            private string[] ids;
            private bool owned;
            private NeoScript.OrderedMap<string, string>? ordered;
            private HashSet<string>? members;
            // A value Set's entry ids by P108 key, built on the first lookup.
            private NeoSetEntryIndex? setEntries;
            private bool useStoredKeys;
            private Member? setEntryMember;
            private NeoWritePlan? setPlan;
            private NSGetterEvaluator.StoredEqualityIndex? equalityIndex;
            private NeoWritePlan? equalityPlan;
            private object? equalityCandidate;
            private int equalityCandidateHash;

            // Pending Contains, Add and Remove share a single choice of key.
            // Primitive values have the same equality as their stored keys.
            // Reuse the client index across transactions instead of serializing
            // every existing element on the first probe of each batch.
            internal string? FindSetEntry(object? candidate, Member member, NeoWritePlan plan,
                NSGetterEvaluator.Context ctx, string? referenceId, Member? declaration)
            {
                if (useStoredKeys)
                    return FindStoredEntry(candidate, member, plan, ctx, referenceId);
                if (equalityIndex is not { Valid: true })
                    equalityIndex = NSGetterEvaluator.CachedStoredEquality(ctx.client, Ownership, Row.id);
                if (equalityIndex == null)
                {
                    TypeBinding type;
                    if (member is BoolMember or IntMember or StringMember { Format: NeoStringFormatKind.Plain })
                        type = TypeBinding.Closed(new TypeHead(member.kind, member.Requirement == NeoMemberRequirementKind.Required));
                    else
                    {
                        type = NeoTypeBindings.FromTypeInfo(NeoNSFunctionRuntime.TypeInfoFromBindingMember(
                            ctx.client, member, NeoScriptExecutor.CollectionRowEnv(ctx.client, Row, CollectionMember ?? declaration),
                            new HashSet<string>()));
                        if (!NSGetterEvaluator.SetDecidesByEquality(Row, type, ctx))
                        {
                            useStoredKeys = true;
                            return FindStoredEntry(candidate, member, plan, ctx, referenceId);
                        }
                    }
                    equalityIndex = BuildSetIndex(member, type, plan, ctx);
                }
                equalityPlan = plan;
                string? found = equalityIndex.Find(candidate);
                equalityCandidate = candidate;
                equalityCandidateHash = equalityIndex.ProbeHash;
                return found;
            }

            private NSGetterEvaluator.StoredEqualityIndex BuildSetIndex(Member member, TypeBinding type,
                NeoWritePlan plan, NSGetterEvaluator.Context ctx)
            {
                IEnumerable<string> Entries()
                {
                    for (int i = 0; i < Count; i++)
                        yield return this[i];
                }
                return NSGetterEvaluator.GetStoredEqualityIndex(Row, type, Ownership, ctx, Entries(),
                    id => plan.TryGet(Ownership, id, out MemberValue? row) ? NSGetterEvaluator.UnwrapRow(row!, ctx, Ownership, member) : null);
            }

            internal PendingList(ArrayMemberValue row, NeoValueOwnership ownership, object? target) : base(row, ownership, target)
            {
                ids = row.value ?? Array.Empty<string>();
                Count = ids.Length;
            }

            internal int Count
            {
                get; private set;
            }

            internal string this[int index] => ordered is null ? ids[index] : ordered.Snapshot()[index];

            private NeoScript.OrderedMap<string, string> Ordered()
            {
                if (ordered is not null)
                    return ordered;
                ordered = new NeoScript.OrderedMap<string, string>(StringComparer.Ordinal);
                for (int i = 0; i < Count; i++)
                    ordered.Add(ids[i], ids[i]);
                return ordered;
            }

            // A short set searches its array instead: most batches make one
            // change, and the ordered map would first copy every entry.
            private const int ArraySetEntries = 64;

            private bool SearchesArray => ordered is null && Count <= ArraySetEntries;

            internal void AddSetEntry(string id, NeoTimestamp now)
            {
                if (SearchesArray)
                {
                    if (Array.IndexOf(ids, id, 0, Count) >= 0)
                        return;
                    if (!owned || Count == ids.Length)
                    {
                        var grown = new string[owned ? Math.Max(4, Count * 2) : Count + 1];
                        Array.Copy(ids, grown, Count);
                        ids = grown;
                        owned = true;
                    }
                    ids[Count] = id;
                }
                else if (!Ordered().Add(id, id))
                {
                    return;
                }
                Count++;
                members?.Add(id);
                setEntries?.Add(SetEntryKey(id), id);
                if (equalityIndex is { Valid: true })
                {
                    equalityIndex.Add(id, equalityCandidate, equalityCandidateHash);
                    equalityIndex.PendingEntries.Add(id);
                    NSGetterEvaluator.PreserveStoredEquality(equalityIndex, Row, equalityPlan!);
                }
                equalityCandidate = null;
                Changes(now);
            }

            internal bool RemoveSetEntry(string id, NeoTimestamp now)
            {
                if (SearchesArray)
                {
                    int index = Array.IndexOf(ids, id, 0, Count);
                    if (index < 0)
                        return false;
                    Own();
                    Array.Copy(ids, index + 1, ids, index, Count - index - 1);
                    ids[Count - 1] = null!;
                }
                else if (!Ordered().Remove(id))
                {
                    return false;
                }
                ForgetSetEntry(id);
                equalityIndex?.Remove(id);
                NSGetterEvaluator.PreserveStoredEquality(equalityIndex, Row, equalityPlan!);
                Count--;
                members?.Remove(id);
                Changes(now);
                return true;
            }


            /// <summary>Whether the list holds <paramref name="id"/>, through a set built once.</summary>
            internal bool Contains(string id)
            {
                if (ordered is not null)
                    return ordered.Contains(id);
                if (members is null)
                {
                    members = new HashSet<string>(StringComparer.Ordinal);
                    for (int index = 0; index < Count; index++)
                        members.Add(ids[index]);
                }
                return members.Contains(id);
            }

            /// <summary>
            /// The id of the value Set entry whose P108 key is <paramref name="key"/>,
            /// through a map built once and kept with the list's changes.
            /// </summary>
            // A lookup selects existing ids, so its writes have no preceding
            // equality probe. Index the selected rows by their own keys.
            internal string? FindStoredEntry(object? candidate, Member member, NeoWritePlan plan,
                NSGetterEvaluator.Context ctx, string? referenceId = null)
            {
                if (member is ClassMember)
                {
                    // Membership alone must never attach a temporary.
                    if (referenceId == null && candidate != null)
                        referenceId = NSGetterEvaluator.ReferenceKeyOf(candidate, ctx) as string;
                    return referenceId is not null && Contains(referenceId) ? referenceId : null;
                }
                string key = NSGetterEvaluator.StoredSetProbeKey(member, candidate, ctx, Row);
                if (setEntries is null)
                {
                    setEntryMember = member;
                    setPlan = plan;
                    setEntries = new NeoSetEntryIndex(Count);
                    for (int index = 0; index < Count; index++)
                        setEntries.Add(SetEntryKey(this[index]), this[index]);
                }
                return setEntries.TryGetValue(key, out string? id) ? id : null;
            }

            internal int IndexOf(string id) => Array.IndexOf(ordered?.Snapshot() ?? ids, id, 0, Count);

            private string SetEntryKey(string id)
            {
                if (!setPlan!.TryGet(Ownership, id, out MemberValue? entry))
                    throw new NSGetterRuntimeError($"Set '{Row.id}' entry '{id}' has no row.");
                return NeoSetEntryKey.Of(setEntryMember!, entry!, setPlan.Client, id => setPlan.TryGet(Ownership, id, out MemberValue? child) ? child : null);
            }

            private void ForgetSetEntry(string id)
            {
                if (setEntries is null)
                    return;
                string key = SetEntryKey(id);
                setEntries.Remove(key, id);
            }

            internal void Insert(int index, string id, NeoTimestamp now)
            {
                if (ordered is not null)
                    Own();
                if (!owned || Count == ids.Length)
                {
                    // The first change copies exactly: most executions make
                    // one, and Seal then stores the copy without another.
                    var grown = new string[owned ? Math.Max(4, Count * 2) : Count + 1];
                    Array.Copy(ids, grown, Count);
                    ids = grown;
                    owned = true;
                }
                Array.Copy(ids, index, ids, index + 1, Count - index);
                ids[index] = id;
                Count++;
                members?.Add(id);
                setEntries?.Add(SetEntryKey(id), id);
                Changes(now);
            }

            /// <summary>Replaces the entry at <paramref name="index"/>, returning the id it held.</summary>
            internal void Reorder(string[] order, NeoTimestamp now)
            {
                if (order.Length != Count)
                    throw new NSGetterRuntimeError("Sort changed the list entry count.");
                ids = order;
                owned = true;
                ordered = null;
                Changes(now);
            }

            internal string Set(int index, string id, NeoTimestamp now)
            {
                Own();
                string previous = ids[index];
                ForgetSetEntry(previous);
                ids[index] = id;
                setEntries?.Add(SetEntryKey(id), id);
                if (members is not null)
                {
                    members.Remove(previous);
                    members.Add(id);
                }
                Changes(now);
                return previous;
            }

            internal string RemoveAt(int index, NeoTimestamp now)
            {
                Own();
                string id = ids[index];
                ForgetSetEntry(id);
                Array.Copy(ids, index + 1, ids, index, Count - index - 1);
                ids[--Count] = null!;
                members?.Remove(id);
                Changes(now);
                return id;
            }

            // Copies the committed row's array before the first change.
            private void Own()
            {
                if (ordered is not null)
                {
                    ids = ordered.Snapshot();
                    ordered = null;
                    owned = false;
                }
                if (owned)
                    return;
                var copy = new string[Count];
                Array.Copy(ids, copy, Count);
                ids = copy;
                owned = true;
            }

            /// <summary>Empties the list, returning the ids it held.</summary>
            internal string[] Clear(NeoTimestamp now, NeoWritePlan? setPlan = null)
            {
                if (setPlan != null && equalityIndex is not { Valid: true })
                {
                    equalityIndex = NSGetterEvaluator.CachedStoredEquality(setPlan.Client, Ownership, Row.id);
                    equalityPlan = setPlan;
                }
                var cleared = ordered is null ? new string[Count] : ordered.Snapshot();
                if (ordered is null)
                    Array.Copy(ids, cleared, Count);
                ordered?.Clear();
                ids = Array.Empty<string>();
                owned = true;
                Count = 0;
                members?.Clear();
                setEntries?.Clear();
                equalityIndex?.Clear();
                NSGetterEvaluator.PreserveStoredEquality(equalityIndex, Row, equalityPlan!);
                Changes(now);
                return cleared;
            }

            /// <summary>Gives the row the exact array it stores.</summary>
            internal void Seal()
            {
                if (ordered is not null)
                    ids = ordered.Snapshot();
                if (Count != ids.Length)
                {
                    var exact = new string[Count];
                    Array.Copy(ids, exact, Count);
                    ids = exact;
                }
                ((ArrayMemberValue)Row).value = ids;
            }

            /// <summary>Seals the row for a reader that keeps its array, which the next change copies.</summary>
            internal void Snapshot()
            {
                Seal();
                owned = false;
            }
        }
    }

    public partial class NeoClient
    {
        private long batchStamp;
        internal long NextBatchStamp() => ++batchStamp;

        // Scripts can read held leaf replacements directly. Reading a
        // structural change commits the rows, and observing a pending
        // collection commits the whole batch. Handlers wait for script exit.
        private NeoWriteBatch? currentScriptWriteBatch;
        private NeoWriteBatch? scriptWriteBatch
        {
            get => currentScriptWriteBatch;
            set => SetReadScope(ref currentScriptWriteBatch, value);
        }
        private int scriptWriteDepth;
        // Plan commits running while a batch is held. Their reads see the
        // committed graph: a batch commit inside one would change it under them.
        private int commitsUnderScriptBatch;

        internal NeoWriteBatch? PendingScriptWrites => scriptWriteBatch;

        private HashSet<object>? scriptGlobalizationValues;
        internal bool InScriptWrites => scriptWriteDepth != 0;

        internal void NoteGlobalizationValue(object? value)
        {
            if (InScriptWrites && value is System.Globalization.CultureInfo or System.Globalization.NumberFormatInfo)
                (scriptGlobalizationValues ??= new HashSet<object>(NeoReferenceEqualityComparer.Instance)).Add(value);
        }

        private void PublishScriptGlobalizationWrites()
        {
            HashSet<object>? values = scriptGlobalizationValues;
            scriptGlobalizationValues = null;
            if (values is null)
                return;
            foreach (object value in values)
                NSGetterEvaluator.PublishGlobalizationWrites(value, this);
        }

        internal void EnterScriptWrites()
        {
            // A getter an execution's writes reach is heard once, after it
            // exits, so its watchers read it once and never mid-execution.
            if (scriptWriteDepth++ == 0)
            {
                BeginChangeBatch();
                BeginWorldWrites();
            }
        }

        internal void ExitScriptWrites()
        {
            if (--scriptWriteDepth != 0)
                return;
            copiedCollections = null;
            replacedStatics = null;
            try
            {
                CommitScriptWrites();
                PublishScriptGlobalizationWrites();
            }
            finally
            {
                scriptGlobalizationValues = null;
                // A callback that disposed this client left the execution
                // running, and what it parked since then holds the client.
                if (isDisposed)
                    ForgetParkedEvaluation();
                // Released into the execution's change batch, when it has
                // one. A nested execution owns its own matching pair.
                try
                {
                    FinishWorldWrites();
                }
                finally
                {
                    EndChangeBatch();
                }
            }
        }

        /// <summary>
        /// A virtual default and its stored override use the same pending
        /// collection. Changing its entries never changes constructor inputs
        /// (see RequiresExpansion). Only a construction boundary needs replay.
        /// </summary>
        internal NeoWriteBatch? ScriptWriteBatch(string rowId) =>
            CanHoldWrite(rowId) ? HoldScriptWrites() : null;

        internal bool CanHoldWrite(string rowId) =>
            CanHoldScriptWrites && !virtualFootprintByRoot.ContainsKey(rowId) && !nestedReplayBoundaries.ContainsKey(rowId);

        private bool CanHoldScriptWrites => InScriptWrites && CanStageWrites;

        private bool CanStageWrites => candidateReadPlan is null
            && candidateReplay is null && replayAllocationScope is null && nestedConstructorCapture is null
            && !isReplayingVirtualInstance;

        private ulong[]? pendingIdScratch;
        private NeoWriteBatch? spareLeaves;

        private NeoWriteBatch HoldScriptWrites()
        {
            if (scriptWriteBatch is null)
            {
                pendingIdScratch ??= new ulong[2 * NeoWriteBatch.Words];
                Array.Clear(pendingIdScratch, 0, pendingIdScratch.Length);
                var batch = spareLeaves;
                spareLeaves = null;
                if (batch == null)
                    batch = new NeoWriteBatch(new NeoWritePlan(this), held: true);
                else
                    batch.ResumeLeaves();
                batch.pendingIds = pendingIdScratch;
                scriptWriteBatch = batch;
            }
            return scriptWriteBatch;
        }

        /// <summary>
        /// The held batch, unless one of its own mutations is staging or a
        /// plan is committing under it: neither may see it commit.
        /// </summary>
        private NeoWriteBatch? CommittableScriptWrites =>
            scriptWriteBatch is { IsStaging: false } batch && commitsUnderScriptBatch == 0 ? batch : null;

        private NeoWriteBatch? ReadableLeaves(string id) =>
            CommittableScriptWrites is { } batch && !batch.HasCollection(id)
                && candidateReadPlan == null && candidateReplay == null && !isReplayingVirtualInstance
                && SetRemovals == null && departedReads == DepartedReads.None && replayDefaultGraph == null
                ? batch : null;

        private MemberValue? PendingLeaf(string id, NeoValueOwnership? ownership, NeoValueNode? node = null, bool observe = true)
        {
            if (ReadableLeaves(id) is not { } batch)
                return null;
            var row = ownership is { } store ? batch.Leaf(store, id) : batch.OverlayLeaf(id, node);
            if (observe && row != null)
                NotePendingRead(id, node);
            return row;
        }

        /// <summary>Commits the held batch.</summary>
        internal void CommitScriptWrites()
        {
            if (CommittableScriptWrites is not { } batch)
                return;
            // A callback may start a new batch before this one finishes.
            batch.pendingIds = null;
            scriptWriteBatch = null;
            // A batch containing only held leaves needs no plan, including
            // when it reaches the end of the script without an earlier read.
            if (batch.OnlyLeaves && TryCommitHeldLeaves(batch))
                return;
            Exception? failure = null;
            bool completed = false;
            try
            {
                batch.Prepare();
                batch.RegisterPublicationHook();
                if (batch.Plan.Rows.Count != 0 || batch.Plan.Bindings.Count != 0 || batch.Plan.ListenerEntries?.Count > 0)
                    CommitScriptPlan(batch.Plan);
                completed = true;
            }
            catch (Exception error)
            {
                failure = error;
                // A failed preparation never published its pending reads. A
                // notification failure after installation is not a rollback.
                if (!batch.Plan.Installed)
                {
                    foreach (string id in batch.CollectionIds)
                        InvalidateGetterMemoForRow(id);
                    InvalidatePendingReads(batch.Plan);
                }
            }
            batch.FinishCommit(failure, completed || batch.Plan.Installed);
        }

        internal bool DeferScriptAllocationCompletion(NeoScriptAllocationTracker tracker,
            NSGetterEvaluator.Context context, in NeoScriptExecutionResult result)
        {
            if (scriptWriteDepth <= 1 || CommittableScriptWrites is not { } batch)
                return false;
            // A scalar-only write cannot retain a temporary at publication.
            // A scalar result has no allocation root to preserve.
            if (batch.OnlyLeaves && !tracker.HasCleanup && IsScalarResult(result.ReturnValue))
                return true;
            tracker.DeferCompletion(batch, context, in result);
            return true;
        }

        internal bool TryFindRemovalParent(NeoWriteBatch batch, NeoValueOwnership scope, string id,
            [NotNullWhen(true)] out string? parent, out NeoValueOwnership parentScope) =>
            TryFindOwningParentRow(scope, id, out parent, out parentScope, batch);

        internal bool CommitRemovedScriptReference(NeoValueOwnership ownership, string id)
        {
            if (CommittableScriptWrites is not { } batch || !batch.RemovesReference(ownership, id))
                return false;
            CommitScriptWrites();
            return true;
        }

        internal bool CommitRemovedScriptAlias(object value, NSGetterEvaluator.Context context)
        {
            if (CommittableScriptWrites is not { } batch || !batch.RemovesAlias(value, context))
                return false;
            CommitScriptWrites();
            return true;
        }

        internal void CommitScriptAttachment(object value)
        {
            if (CommittableScriptWrites is not { } batch || !batch.HasPendingAttachment(value))
                return;
            // Committing the collection that gained it on every use would
            // cost that collection's length each time.
            if (batch.SettleMovedRow(value))
                CommitScriptRows();
            else
                CommitScriptWrites();
        }

        /// <summary>Commits the collections held writes let go that the box <paramref name="value"/> holds, so a slot can take them.</summary>
        internal void CommitLetGoCollections(object? value, NSGetterEvaluator.Context context)
        {
            if (value is NeoBox box && CommittableScriptWrites is { } batch && batch.SettleLetGoCollections(box.Payload, context))
                CommitScriptRows();
        }

        /// <summary>Commits the rows the held batch staged, leaving its collections pending.</summary>
        internal void CommitScriptRows()
        {
            if (CommittableScriptWrites is not { } batch || TryCommitHeldLeaves(batch))
                return;
            if (batch.HasPlacement)
            {
                CommitScriptWrites();
                return;
            }
            if (batch.TakeRows() is NeoWritePlan rows)
            {
                try
                {
                    CommitScriptPlan(rows);
                }
                catch
                {
                    if (!rows.Installed)
                        InvalidatePendingReads(rows);
                    throw;
                }
            }
        }

        /// <summary>
        /// Commits a saved object's held move to another partition. Its rows
        /// are stamped then, and reading one of them wouldn't commit the batch.
        /// </summary>
        internal void CommitScriptMoves()
        {
            if (CommittableScriptWrites is { HasSavedMoves: true })
                CommitScriptRows();
        }

        /// <summary>
        /// Commits what the held batch holds of <paramref name="id"/> before
        /// anything reads or writes it.
        /// </summary>
        internal void ObserveScriptWrites(string id, NeoValueNode? node = null)
        {
            if (CommittableScriptWrites is not { } batch || !batch.Touches(id, node))
                return;
            CommitTouched(batch, id);
        }

        private void CommitTouched(NeoWriteBatch batch, string id)
        {
            if (batch.HasCollection(id))
                CommitScriptWrites();
            else
                CommitScriptRows();
        }

        // A getter can have read staged scalars before validation failed.
        // No publication will arrive to invalidate those provisional answers.
        private void InvalidatePendingReads(NeoWritePlan plan)
        {
            foreach (var key in plan.Rows.Keys)
                InvalidateGetterMemoForRow(key.id);
        }

        internal bool HasPendingScriptWrites => scriptWriteBatch is not null;

        /// <summary>Whether the held batch releases a row, which an alias of it must see committed.</summary>
        internal bool HoldsScriptReleases => scriptWriteBatch is { HasReleases: true };

        /// <summary>Whether the held batch releases a row or holds a pending attachment, either of which a read of the value commits.</summary>
        internal bool HoldsScriptAliases => scriptWriteBatch is { } batch && (batch.HasReleases || batch.HasAttachments);

        /// <summary>
        /// Whether a committed grid observation has to settle held changes.
        /// </summary>
        private bool HasPendingGridWrites => CommittableScriptWrites is { AffectsGrid: true };

        /// <summary>
        /// Commits what a grid query must see: the batch's rows, and its
        /// collections only when a built layer index read one. A layer not
        /// yet built reads, and so commits, what it needs as it builds.
        /// </summary>
        internal void CommitScriptWritesForGrid(string? gridId = null)
        {
            if (CommittableScriptWrites is not { AffectsGrid: true } batch || gridId != null && !batch.Affects(gridId))
                return;
            if (batch.HasPlacement || batch.NeedsCollections(gridId))
                CommitScriptWrites();
            else
                CommitScriptRows();
        }

        /// <summary>
        /// Commits a batch plan as the execution's own write: never into a
        /// replay or candidate a read inside it observed the batch from.
        /// </summary>
        private void CommitScriptPlan(NeoWritePlan plan)
        {
            CandidateReplay? candidate = candidateReplay;
            NeoWritePlan? readPlan = candidateReadPlan;
            ReplayAllocationScope? scope = replayAllocationScope;
            NestedConstructorCapture? capture = nestedConstructorCapture;
            candidateReplay = null;
            candidateReadPlan = null;
            replayAllocationScope = null;
            nestedConstructorCapture = null;
            try
            {
                plan.Rebase();
                plan.Commit();
            }
            finally
            {
                candidateReplay = candidate;
                candidateReadPlan = readPlan;
                replayAllocationScope = scope;
                nestedConstructorCapture = capture;
            }
        }
    }
}
