// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Member = NeoCompose.Runtime.Json.Member;
using TypeInfo = NeoCompose.Runtime.Json.TypeInfo;

namespace NeoCompose.Runtime
{
    /// <summary>
    /// P127 §1.2, §1.3 and §14: what an <c>object</c>, <c>ValueType</c>,
    /// <c>Enum</c>, <c>Type</c>, <c>CultureInfo</c> or
    /// <c>NumberFormatInfo</c> slot holds, crossed to and from C#.
    /// </summary>
    public static partial class NeoGeneratedTypesSupport
    {
        // The C# object a box row reads as for the rest of the run: the box
        // last read from the row, or the one written into it (§1.2). A write
        // replaces the row, so the slot reads its new box; a reload builds
        // new rows, so each slot reads its own box, and two slots that shared
        // one box before the reload no longer share it.
        private static readonly ConditionalWeakTable<MemberValue, object> rowBoxes = new();
        private static readonly ConditionalWeakTable<MemberValue, object> readOnlyRowBoxes = new();

        // The held type of a collection view or delegate read from a box, so
        // writing it back stores the type it was read as.
        private static readonly ConditionalWeakTable<object, TypeBinding> heldTypes = new();

        // Conversion depends on the client's schema and generated factories.
        private sealed class ClrBoxIdentities
        {
            internal readonly ConditionalWeakTable<object, NeoBox> ToNeo = new();
            internal readonly ConditionalWeakTable<NeoBox, object> ToClr = new();
        }

        private static readonly ConditionalWeakTable<NeoClient, ClrBoxIdentities> clrBoxIdentities = new();

        // A stored object identifies the collection family and its arguments.
        // Keep the closed type alongside its reader for nested collections.
        internal readonly struct BoxView
        {
            internal readonly Type Type;
            internal readonly Func<NeoClient, Member, NeoMember, object?> Read;

            private BoxView(Type type, Func<NeoClient, Member, NeoMember, object?> read)
            {
                Type = type;
                Read = read;
            }

            internal static BoxView For<T>() => new(typeof(T), ReadThroughCodec<T>);
        }

        private static readonly ConcurrentDictionary<(Type Family, Type Entry, Type? Key), (BoxView ReadOnly, BoxView Writable)> boxViews = new();

        internal static void RegisterBoxViews<TView, TWritable>(Type family, Type entry, Type? key = null) where TWritable : TView =>
            boxViews[(family, entry, key)] = (BoxView.For<TView>(), BoxView.For<TWritable>());

        private static readonly ConcurrentDictionary<Type, Func<NeoMemberDelegate, NeoClient, Delegate>> delegateBinders = new();

        /// <summary>
        /// An object field's value (P127 §1.2, §14): null, a generated class
        /// value, or the C# value a box holds. Repeat reads of one stored box
        /// return the same object.
        /// </summary>
        public static object? ReadObjectValue(NeoMemberObject node) => node.ReadObject();

        /// <summary>
        /// The write payload for an object field (§1.3, §14): null, a
        /// generated class value, <c>new object()</c>, a primitive, string,
        /// Unity vector, <c>Color</c>, <c>Sprite</c>, <c>AudioClip</c>,
        /// <c>NeoDialogueReference</c>, <c>NeoReference&lt;T&gt;</c>,
        /// generated enum, <c>ValueTuple</c>, collection, <c>NeoDelegate</c>,
        /// <c>Type</c>, invariant <c>CultureInfo</c>,
        /// <c>NumberFormatInfo</c> or built-in comparer. The field must be
        /// able to hold it.
        /// </summary>
        public static NeoValueWritePayload? ObjectValue(NeoClient client, NeoMemberObject node, object? value)
        {
            if (value is null)
                return NeoValueWritePayload.FromValue(null);
            // Writing back the collection the slot already holds keeps it.
            if (value is INeoCollectionView { CollectionNode: { value: { } held } } && ReferenceEquals(held, node.value))
                return NeoValueWritePayload.FromValueReference(held.id);
            var parent = node.parent as NeoMemberClass;
            return ObjectWritePayload(client, node.member, node.member.name, node.ownership, value, new NeoSlotContext(client, parent?.value, parent?.member));
        }

        /// <summary>
        /// The write payload for a new <c>object</c> entry of
        /// <paramref name="collection"/>: a list, set or dictionary entry
        /// stores what an object field stores (§1.3).
        /// </summary>
        internal static NeoValueWritePayload? ObjectEntryValue(NeoClient client, ObjectMember entry, NeoMember collection, object? value)
        {
            if (value is null)
                return NeoValueWritePayload.FromValue(null);
            NeoValueOwnership ownership = client.ChildOwnership(entry, collection.ownership);
            return ObjectWritePayload(client, entry, collection.member.name, ownership, value, new NeoSlotContext(client));
        }

        private static NeoValueWritePayload ObjectWritePayload(
            NeoClient client,
            ObjectMember slot,
            string name,
            NeoValueOwnership ownership,
            object value,
            in NeoSlotContext slotContext)
        {
            object unwrapped = NSGetterEvaluator.UnwrapHostComparer(value, client)!;
            if (unwrapped is not NSGetterEvaluator.NeoBuiltInComparer)
                value = unwrapped;
            if (value is NeoGeneratedClassValue generated)
            {
                RequireObjectSlotHolds(client, slot, name, new ObjectMemberValue { id = name, classId = generated.classId }, slotContext);
                return ValueReference(generated);
            }
            var rows = new List<MemberValue>();
            var context = client.RentDirectFunctionContext(ownership);
            try
            {
                if (NSGetterEvaluator.ConstructorReferenceOf(value, context) is { valueId: { Length: > 0 } } comparerRow)
                {
                    if (!client.TryGetValue(comparerRow.ownership ?? ownership, comparerRow.valueId, out var row))
                        throw new InvalidOperationException($"Comparer row '{comparerRow.valueId}' is missing.");
                    RequireObjectSlotHolds(client, slot, name, row!, slotContext);
                    return NeoValueWritePayload.FromValueReference(comparerRow.valueId);
                }
                // A class value inside a box is imported as one assigned to a
                // field of the held type is: copied from Asset or Save data,
                // adopted from Session, refused when it has another owner.
                return NeoValueWritePayload.FromValue(ObjectSlotPayload(
                    client,
                    slot,
                    name,
                    ownership,
                    value,
                    slotContext,
                    rows,
                    item => NSGetterEvaluator.ConstructorReferenceOf(item, context) is { valueId: { Length: > 0 } } source
                        ? new NeoConstructorValueReference(client.ImportValueReference(ownership, source.valueId), ownership)
                        : null));
            }
            finally
            {
                client.ReturnDirectFunctionContext(context, null);
            }
        }

        /// <summary>
        /// The write payload for a NeoScript box or <c>Type</c> value
        /// assigned to <paramref name="slot"/> (§1.3). A class value inside
        /// the box is imported as a C# write imports it.
        /// </summary>
        internal static NeoValuePayload EvaluatorObjectPayload(
            NeoClient client,
            ObjectMember slot,
            NeoValueOwnership ownership,
            object value,
            NSGetterEvaluator.Context context,
            string? destinationId = null,
            NeoWritePlan? plan = null,
            CollectionInsertion? insertion = null)
        {
            // When the caller owns an insertion it publishes the finalized row.
            bool publishBox = insertion is null;
            if (IsBoxedCollection(client, value))
                return EvaluatorCollectionBox(client, slot, ownership, (NeoBox)value, context,
                    destinationId ?? NeoGeneratedTypesSupport.NewRowId(), plan, insertion, publishBox);
            // What the tuple this write replaces holds moves into its box.
            string? replacedTuple = destinationId is not null && IsTupleRow(client, ownership, destinationId) ? destinationId : null;
            if (value is NeoBox box)
                insertion = insertion?.ForBox(BoxedCollectionRefusal(client, box, slot.name))
                    ?? new CollectionInsertion(plan, context, ownership, BoxedCollectionRefusal(client, box, slot.name), replacing: replacedTuple);
            NeoConstructorValueReference? Reference(object? item)
            {
                if (NSGetterEvaluator.ConstructorReferenceOf(item, context) is not { valueId: { Length: > 0 } } source)
                    return null;
                bool kept = plan is null || replacedTuple is not null
                    && IsReleasedBy(client, ownership, source.ownership, source.valueId, replacedTuple);
                return new NeoConstructorValueReference(kept ? source.valueId
                    : NeoScriptExecutor.ImportClassValueReference(plan!, client, ownership, source.valueId, context), ownership);
            }
            NeoValuePayload payload = ObjectSlotPayload(
                client,
                slot,
                slot.name,
                ownership,
                value,
                new NeoSlotContext(client),
                new List<MemberValue>(),
                Reference, insertion,
                value is NeoBox heldBox && insertion?.Destination(destinationId)?.valueType?.Equals(heldBox.ValueType) == true ? destinationId : null);
            // Constructor provenance must reuse the box the body stored,
            // rather than trying to attach its adopted tuple children again.
            if (publishBox && value is NeoBox { ValueType: { Head: { Type: MemberKind.Tuple } } } tupleBox && destinationId is not null)
                insertion!.Publish(slot, tupleBox,
                    MemberValueFactory.Create(slot, payload, destinationId, NeoTimestamp.Now(), NeoTimestamp.Now()));
            return payload;
        }

        internal static bool IsBoxedCollection(NeoClient client, object? value) =>
            value is NeoBox box && client.TypeRules.Box(box.ValueType).Member is { } member && IsCollectionMember(member);

        private static string BoxedCollectionRefusal(NeoClient client, NeoBox box, string label) =>
            $"Writing a boxed {NeoTypeNames.Of(box.ValueType, client.ProjectDataForRuntime)} into {label} would share a collection already owned by another slot. Call Clone() or use Reference.";

        private static void ValidateBoxedConstructorArguments(NeoResolvedDeclaredConstructor resolved, object?[] values, NSGetterEvaluator.Context ctx)
        {
            if (resolved.link.record is not { } record)
                return;
            for (int index = 0; index < values.Length; index++)
            {
                if (values[index] is not NeoBox box)
                    continue;
                string label = $"constructor argument '{NeoClient.ConstructorParameterId(record, index)}'";
                string refusal = BoxedCollectionRefusal(resolved.client, box, label);
                var plan = new NeoWritePlan(resolved.client);
                var insertion = new CollectionInsertion(plan, ctx, NeoValueOwnership.Session, refusal);
                // Preparing the complete payload checks nested ownership before
                // the constructor body can observe or mutate its arguments.
                EvaluatorObjectPayload(resolved.client,
                    new ObjectMember { id = label, name = label, kind = MemberKind.Object },
                    NeoValueOwnership.Session, box, ctx, plan: plan, insertion: insertion);
            }
        }

        private static NeoValuePayload EvaluatorCollectionBox(
            NeoClient client, ObjectMember slot, NeoValueOwnership ownership, NeoBox box,
            NSGetterEvaluator.Context context, string id, NeoWritePlan? plan, CollectionInsertion? insertion, bool publishBox)
        {
            plan ??= insertion?.plan;
            Member held = client.TypeRules.Box(box.ValueType).Member!;
            string refusal = insertion?.boxedRefusal ?? BoxedCollectionRefusal(client, box, slot.name);
            RequireObjectSlotHolds(client, slot, slot.name, new NullMemberValue { id = id, valueType = box.ValueType }, new NeoSlotContext(client));
            if (NSGetterEvaluator.FindRowReference(box.Payload, context) is { } existing)
            {
                MemberValue? stored;
                bool taken = existing.valueId != id || existing.ownership != ownership;
                if (!taken)
                    client.TryGetValue(ownership, id, out stored);
                // A box takes the entries of a collection another slot let go
                // of, as a typed slot takes its row.
                else if (plan is not null && client.TakesRetainedRoot(existing.ownership, existing.valueId, ownership))
                {
                    string takenId = NeoScriptExecutor.ImportClassValueReference(plan, client, ownership, existing.valueId, context);
                    stored = plan.Resolve(ownership, takenId);
                    plan.Remove(ownership, takenId);
                    // A held import already moved the aliases to this store.
                    // Otherwise they still name the row where it was.
                    NeoValueOwnership from = plan.HeldBy is null ? existing.ownership : ownership;
                    NSGetterEvaluator.AfterHeldCommit(plan, () =>
                        NSGetterEvaluator.RetargetCachedRowAfterShadow(context, null, from, takenId, ownership, id));
                }
                else
                    throw new NSGetterRuntimeError(refusal);
                object? raw = stored switch
                {
                    ArrayMemberValue array => array.value,
                    ObjectMemberValue map => map.value,
                    _ => throw new NSGetterRuntimeError($"Collection row '{existing.valueId}' is missing."),
                };
                var kept = NeoValuePayload.Boxed(raw, box.ValueType, held, Array.Empty<MemberValue>(), box);
                if (taken && publishBox)
                    new CollectionInsertion(plan, context, ownership, refusal)
                        .Publish(held, box, MemberValueFactory.Create(slot, kept, id, NeoTimestamp.Now(), NeoTimestamp.Now()));
                return kept;
            }
            insertion = insertion?.ForBox(refusal) ?? new CollectionInsertion(plan, context, ownership, refusal);
            bool bindAlias = insertion.Reserve(held, box.Payload);
            var rows = new List<MemberValue>();
            NeoTimestamp now = NeoTimestamp.Now();
            object? rawPayload = ComputeRuntimeConstructorPayload(client, held, box.Payload, rows, now,
                // A class value in a boxed collection is placed as one in a typed collection is.
                item => ImportCollectionItem(client, ownership, item, context, plan, insertion), NeoGenericResolution.EmptyEnv,
                slot.name, scope: null, insertion: insertion,
                selections: plan is null ? null : new LocalCollectionSelections.Materialization(plan, context, ownership));
            var payload = NeoValuePayload.Boxed(rawPayload, box.ValueType, held, rows, box);
            if (publishBox && bindAlias)
                insertion.Publish(held, box, MemberValueFactory.Create(slot, payload, id, now, now));
            return payload;
        }

        /// <summary>
        /// The payload an object slot stores for a non-null C# value that
        /// isn't a class value: a <c>Type</c>, <c>CultureInfo</c> or
        /// <c>NumberFormatInfo</c> slot's own payload, or a box.
        /// </summary>
        private static NeoValuePayload ObjectSlotPayload(
            NeoClient client,
            ObjectMember slot,
            string name,
            NeoValueOwnership ownership,
            object value,
            in NeoSlotContext slotContext,
            List<MemberValue> rows,
            Func<object?, NeoConstructorValueReference?> valueReference,
            CollectionInsertion? insertion = null,
            string? destinationId = null)
        {
            client.NoteGlobalizationValue(value);
            if (slot.objectType is NeoObjectTypeKind.Type or NeoObjectTypeKind.CultureInfo or NeoObjectTypeKind.NumberFormatInfo)
            {
                JObject declared = DeclaredPayload(client, slot.objectType.Value, name, value);
                return NeoValuePayload.Declared(declared, IsEvaluatorValue(value) ? null : value);
            }
            // An evaluator box already names its held type (§1.2).
            if (value is NeoBox box)
                return BoxedPayload(client, slot, name, ownership, box.ValueType, box.Payload, null, box, slotContext, rows, valueReference, insertion, destinationId);
            JObject? comparer = IsComparer(value) ? ComparerPayload(client, name, value) : null;
            TypeBinding valueType = comparer is null ? HeldType(client, name, value) : ComparerType(client, name, comparer);
            return BoxedPayload(client, slot, name, ownership, valueType, value, comparer, value as NeoTypeValue, slotContext, rows, valueReference, insertion, destinationId);
        }

        /// <summary>
        /// The box of <paramref name="value"/> held as <paramref name="valueType"/>
        /// (§1.3). <paramref name="evaluatorValue"/> is the evaluator's box or
        /// <c>Type</c> value when it wrote it, and the row reads back as that
        /// box (§1.2).
        /// </summary>
        private static NeoValuePayload BoxedPayload(
            NeoClient client,
            ObjectMember slot,
            string name,
            NeoValueOwnership ownership,
            TypeBinding valueType,
            object? value,
            JObject? comparer,
            object? evaluatorValue,
            in NeoSlotContext slotContext,
            List<MemberValue> rows,
            Func<object?, NeoConstructorValueReference?> valueReference,
            CollectionInsertion? insertion = null,
            string? destinationId = null)
        {
            RequireObjectSlotHolds(client, slot, name, new NullMemberValue { id = name, valueType = valueType }, slotContext);
            NeoBoxForm form = client.TypeRules.Box(valueType);
            switch (form.Kind)
            {
                case NeoBoxFormKind.Identity:
                    return NeoValuePayload.Boxed(null, valueType, null, Array.Empty<MemberValue>(), evaluatorValue is null ? value : evaluatorValue as NeoBox);
                case NeoBoxFormKind.Comparer:
                    comparer ??= value is NSGetterEvaluator.NeoBuiltInComparer builtIn ? builtIn.StoredPayload()
                        : throw new InvalidOperationException($"Object field '{name}' requires a comparer payload.");
                    return NeoValuePayload.Boxed(comparer, valueType, null, Array.Empty<MemberValue>(), value);
                case NeoBoxFormKind.Member:
                    break;
                default:
                    throw new InvalidOperationException($"Cannot write object field '{name}': {form.Invalid}");
            }
            Member held = form.Member!;
            object? payload = BoxPayload(client, held, name, ownership, value!, rows, valueReference, insertion, destinationId);
            // A collection box reads as a view over its new row, not as the
            // collection it was copied from, and an evaluator value is no C#
            // object.
            object? origin = evaluatorValue is not null ? evaluatorValue as NeoBox : IsCollectionMember(held) ? null : value;
            if (payload is NeoValuePayload collection)
            {
                var box = NeoValuePayload.Boxed(collection.value, valueType, held, rows, origin);
                box.comparer = collection.comparer;
                return box;
            }
            return NeoValuePayload.Boxed(payload, valueType, held, rows, origin);
        }

        /// <summary>
        /// A factory's <c>object</c> constructor argument (P127 §14): the box
        /// row, minted into <paramref name="rows"/> with the rows its payload
        /// references. The new value is Session data until it's attached.
        /// </summary>
        private static string MaterializeObjectBox(
            NeoClient client,
            ObjectMember slot,
            object value,
            List<MemberValue> rows,
            NeoTimestamp now,
            Func<object?, NeoConstructorValueReference?> valueReference,
            string path,
            CollectionInsertion? insertion = null,
            string? destinationId = null)
        {
            if (insertion is not null && value is NeoBox box && insertion.TryBox(value, out var existing))
            {
                if (box.ReleasedCollection || insertion.KeptBoxRow(value) is not null)
                    throw new NSGetterRuntimeError("Collection value is already owned by another entry. Use .Clone() to attach a separate value.");
                return existing;
            }
            string valueId = destinationId ?? insertion?.KeptBoxRow(value) ?? NeoGeneratedTypesSupport.NewRowId();
            if (insertion is not null && value is NeoBox)
            {
                insertion.RememberBox(value, valueId);
                NeoValuePayload collection = EvaluatorObjectPayload(client, slot, insertion.ownership, value,
                    insertion.context, valueId, insertion: insertion);
                rows.AddRange(collection.valueRows);
                MemberValue row = MemberValueFactory.Create(slot, collection, valueId, now, now);
                rows.Add(row);
                if (((NeoBox)value).ValueType.Head?.Type == MemberKind.Tuple || IsBoxedCollection(client, value))
                    insertion.Publish(slot, value, row);
                return valueId;
            }
            var boxRows = new List<MemberValue>();
            NeoValuePayload payload = ObjectSlotPayload(client, slot, path, NeoValueOwnership.Session, value, new NeoSlotContext(client), boxRows, valueReference, insertion);
            rows.AddRange(boxRows);
            rows.Add(MemberValueFactory.Create(slot, payload, valueId, now, now));
            return valueId;
        }

        private static void RequireObjectSlotHolds(NeoClient client, Member slot, string name, MemberValue probe, in NeoSlotContext context)
        {
            if (client.TypeRules.SlotViolation(slot, probe, context) is string refusal)
                throw new InvalidOperationException($"Cannot write object field '{name}': {refusal}");
        }

        /// <summary>
        /// The class an object slot's value is an instance of, or null for a
        /// value it boxes. An evaluator class value, such as an initializer's
        /// <c>new Pen&lt;int&gt;()</c>, is held by reference as a C# one is (§1.2).
        /// </summary>
        private static string? HeldClassId(NeoClient client, object value, Func<object?, NeoConstructorValueReference?> valueReference)
        {
            switch (value)
            {
                case NeoGeneratedClassValue generated:
                    return generated.classId;
                case NeoScriptObject { attachedId: null } detached:
                    return detached.plan.classId;
                case IDictionary<string, object?>:
                    if (valueReference(value) is not { valueId: { Length: > 0 } valueId } source)
                        return null;
                    if (!client.TryGetValue(source.ownership ?? NeoValueOwnership.Session, valueId, out MemberValue? row))
                        return null;
                    return string.IsNullOrEmpty(row.classId) ? null : row.classId;
                default:
                    return null;
            }
        }

        private static bool IsCollectionMember(Member member) => member switch
        {
            ListMember or DictionaryMember => true,
            EnumMember { Selection: NeoMemberSelectionKind.Multi } => true,
            LookupMember { Selection: NeoMemberSelectionKind.Multi } => true,
            DialogueLookupMember { Selection: NeoMemberSelectionKind.Multi } => true,
            _ => false,
        };

        /// <summary>Whether <paramref name="value"/> is the evaluator's own value, which C# never reads back.</summary>
        private static bool IsEvaluatorValue(object? value) => value is NeoBox or NeoTypeValue or NSGetterEvaluator.NeoBuiltInComparer;

        /// <summary>The closed type a C# value boxes as (§1.2), or a refusal naming the slot and the C# type.</summary>
        private static TypeBinding HeldType(NeoClient client, string name, object value)
        {
            if (value is NeoTypeValue)
                return TypeBinding.Closed(new TypeHead(MemberKind.Object, true, objectType: NeoObjectTypeKind.Type));
            if (value is INeoCollectionView view)
                return CollectionViewType(client, name, view);
            if (!value.GetType().IsValueType && heldTypes.TryGetValue(value, out TypeBinding? read))
                return read;
            switch (value)
            {
                case Type:
                    return TypeBinding.Closed(new TypeHead(MemberKind.Object, true, objectType: NeoObjectTypeKind.Type));
                case CultureInfo:
                    return TypeBinding.Closed(new TypeHead(MemberKind.Object, true, objectType: NeoObjectTypeKind.CultureInfo));
                case NumberFormatInfo:
                    return TypeBinding.Closed(new TypeHead(MemberKind.Object, true, objectType: NeoObjectTypeKind.NumberFormatInfo));
            }
            if (BindingOfClr(client, value.GetType()) is TypeBinding binding && binding.Kind == TypeBindingKind.Closed)
                return binding;
            throw new NotSupportedException($"Object field '{name}' can't store a {CSharpTypeName(value.GetType())}, which has no NeoScript type.");
        }

        /// <summary>
        /// A Neo collection view's type. A view the slot doesn't own belongs
        /// to another slot, and only a <c>Reference</c> shares a row, so it
        /// copies only from immutable asset data.
        /// </summary>
        private static TypeBinding CollectionViewType(NeoClient client, string name, INeoCollectionView view)
        {
            if (view.CollectionNode is not NeoMember node)
                throw new NotSupportedException($"Object field '{name}' can't store a pending {CSharpTypeName(view.GetType())}; attach its owner first.");
            if (node.ownership != NeoValueOwnership.Asset)
            {
                throw new InvalidOperationException(
                    $"Cannot write object field '{name}': the {CSharpTypeName(view.GetType())} already belongs to another field, and only a Reference shares a collection. Copy it into a new collection first.");
            }
            if (heldTypes.TryGetValue(view, out TypeBinding? read))
                return read;
            TypeInfo typeInfo = NeoNSFunctionRuntime.TypeInfoFromBindingMember(
                client,
                node.member,
                NodeEnv(client, node),
                new HashSet<string>(StringComparer.Ordinal),
                NeoNSFunctionRuntime.BindingTypeProjection.Stored);
            return Erased(NeoTypeBindings.FromTypeInfo(NeoTypeRules.Declared(typeInfo)));
        }

        private static IReadOnlyDictionary<string, NeoGenericEnvEntry> NodeEnv(NeoClient client, NeoMember node)
        {
            if (NeoTypeSources.EntryStamp(client, node.value, node.member) is { } stamp)
                return NeoGenericResolution.EnvFromStamp(client, stamp);
            if (node.parent is NeoMemberClass parentClass)
                return parentClass.GenericEnv;
            return NeoGenericResolution.EmptyEnv;
        }

        /// <summary>
        /// A held type erases nullable references and tuple labels at every
        /// depth (§1.3, §12.1); a value type keeps its <c>?</c>.
        /// </summary>
        internal static TypeBinding Erased(TypeBinding binding)
        {
            if (binding.Kind != TypeBindingKind.Closed)
                return binding;
            // A binding is immutable, so it erases once. An erased binding is its own answer.
            return binding.erased ??= EraseClosed(binding);
        }

        private static TypeBinding EraseClosed(TypeBinding binding)
        {
            TypeHead head = binding.Head!.WithoutNames();
            if (!head.Required && !TypeBindings.IsValueType(head))
                head = head.WithRequired(true);
            bool sameHead = ReferenceEquals(head, binding.Head);
            Dictionary<string, TypeBinding>? erased = null;
            if (binding.BindingMap is { } bindings)
            {
                foreach (KeyValuePair<string, TypeBinding> pair in bindings)
                {
                    TypeBinding argument = Erased(pair.Value);
                    if (ReferenceEquals(argument, pair.Value))
                        continue;
                    erased ??= new Dictionary<string, TypeBinding>(bindings, StringComparer.Ordinal);
                    erased[pair.Key] = argument;
                }
            }
            if (sameHead && erased is null)
                return binding;
            TypeBinding result = TypeBinding.Closed(head, erased ?? binding.BindingMap);
            result.erased = result;
            return result;
        }

        /// <summary>A box's payload, stored as a field of its held type stores its value (§1.3).</summary>
        private static object? BoxPayload(
            NeoClient client,
            Member held,
            string name,
            NeoValueOwnership ownership,
            object value,
            List<MemberValue> rows,
            Func<object?, NeoConstructorValueReference?> valueReference,
            CollectionInsertion? insertion = null,
            string? destinationId = null)
        {
            switch (held)
            {
                case ObjectMember { objectType: NeoObjectTypeKind declared }:
                    return DeclaredPayload(client, declared, name, value);
                case DelegateMember when value is NeoDelegateValue evaluated:
                    {
                        NeoDelegateValue persisted = evaluated.PersistedCopy();
                        if (ownership != NeoValueOwnership.User)
                            client.CheckDelegateReferences(ownership, persisted);
                        return persisted;
                    }
                case DelegateMember:
                    {
                        NeoDelegateValue binding = NeoMemberDelegate.PersistedBindingOf((Delegate)value, out NeoClient? source)!;
                        // User data takes only a delegate read from the user
                        // client, and Save data none that names User data.
                        if (ownership != NeoValueOwnership.User)
                            client.CheckDelegateReferences(ownership, binding);
                        else if (!ReferenceEquals(source, client))
                            throw new InvalidOperationException(NeoClient.UserDelegateProvenanceError);
                        return binding;
                    }
            }
            return ComputeRuntimeConstructorPayload(client, held, value, rows, NeoTimestamp.Now(),
                valueReference, NeoGenericResolution.EmptyEnv, name, scope: null, insertion: insertion, destinationId: destinationId);
        }

        // ------------------------------------------------------------------
        // Type, CultureInfo and NumberFormatInfo payloads (§12.1).
        // ------------------------------------------------------------------

        private static JObject DeclaredPayload(NeoClient client, NeoObjectTypeKind objectType, string name, object value)
        {
            switch (objectType)
            {
                case NeoObjectTypeKind.Type when value is NeoTypeValue evaluated:
                    return new JObject { ["type"] = JObject.FromObject(evaluated.Binding) };
                case NeoObjectTypeKind.Type when value is Type type:
                    {
                        TypeBinding binding = BindingOfClr(client, type)
                            ?? throw new NotSupportedException($"Object field '{name}' can't store typeof({CSharpTypeName(type)}), which names no NeoScript type.");
                        return new JObject { ["type"] = JObject.FromObject(binding) };
                    }
                case NeoObjectTypeKind.CultureInfo when value is CultureInfo culture:
                    return CulturePayload(name, culture);
                case NeoObjectTypeKind.NumberFormatInfo when value is NumberFormatInfo format:
                    return NeoStorablePayloads.Encode(format);
                default:
                    throw new InvalidOperationException(
                        $"Cannot write object field '{name}': a {NeoTypeNames.ObjectName(objectType)} slot can't hold a {CSharpTypeName(value.GetType())}.");
            }
        }

        private static JObject CulturePayload(string name, CultureInfo culture)
        {
            if (culture.Name.Length > 0)
                throw new NSGetterRuntimeError($"Object field '{name}' can't store the culture '{culture.Name}': only the invariant culture can be stored until named cultures ship (#2222).", NeoErrorContract.NeoNotSupportedError);
            return NeoStorablePayloads.Encode(culture);
        }

        /// <summary>
        /// A <c>Type</c>, <c>CultureInfo</c> or <c>NumberFormatInfo</c>
        /// slot's value, the same object for the rest of the run. A node that
        /// can't write the slot reads a writable culture or number format as
        /// a read-only copy (see <see cref="ReadOnlyCopy"/>).
        /// </summary>
        internal static object ReadDeclared(NeoClient client, ObjectMember slot, MemberValue row, bool writable)
        {
            if (!writable && readOnlyRowBoxes.TryGetValue(row, out object? readOnly))
                return readOnly;
            if (rowBoxes.TryGetValue(row, out object? cached))
                return writable ? cached : Remember(row, cached, false);
            return Remember(row, ReadDeclaredPayload(client, slot.objectType!.Value, row, slot.name), writable);
        }

        /// <summary>
        /// What a node that can't write its slot reads a culture or number
        /// format as (§12.1): a read-only copy of a writable one, so a C#
        /// write throws, as a vector write through a read-only owner does,
        /// instead of changing Asset data or a value the node doesn't own.
        /// </summary>
        private static object ReadOnlyCopy(object read) => read switch
        {
            CultureInfo { IsReadOnly: false } culture => NeoScript.Globalization.NeoCultures.ReadOnly(culture),
            NumberFormatInfo { IsReadOnly: false } format => NeoScript.Globalization.NeoNumberFormatInfos.ReadOnly(format),
            _ => read,
        };

        private static object ReadDeclaredPayload(NeoClient client, NeoObjectTypeKind objectType, MemberValue row, string name)
        {
            if (row is not PayloadMemberValue { value: JObject payload })
                throw new InvalidOperationException($"Object field '{name}' holds value '{row.id}', which isn't a {NeoTypeNames.ObjectName(objectType)} payload.");
            switch (objectType)
            {
                case NeoObjectTypeKind.Type:
                    {
                        TypeBinding binding = TypeBindings.Read((JObject)payload["type"]!, $"Object field '{name}' type");
                        return ClrTypeOf(client, binding)
                            ?? throw new NotSupportedException(
                                $"Object field '{name}' holds typeof({NeoTypeNames.Of(binding, client.ProjectDataForRuntime)}), which has no C# type in this project.");
                    }
                case NeoObjectTypeKind.CultureInfo:
                    return ReadCulture(payload);
                default:
                    return ReadNumberFormat(payload);
            }
        }

        private static CultureInfo ReadCulture(JObject payload)
        {
            NeoStorablePayloads.ValidateCultureInfo(payload, "CultureInfo");
            if (payload[NeoStorablePayloads.InvariantKey] is not null)
                return CultureInfo.InvariantCulture;
            var culture = new CultureInfo("")
            {
                NumberFormat = ReadNumberFormat((JObject)payload["numberFormat"]!),
            };
            return payload.Value<bool>(NeoStorablePayloads.ReadOnlyKey) ? CultureInfo.ReadOnly(culture) : culture;
        }

        private static NumberFormatInfo ReadNumberFormat(JObject payload)
        {
            NeoStorablePayloads.ValidateNumberFormatInfo(payload, "NumberFormatInfo");
            if (payload[NeoStorablePayloads.InvariantKey] is not null)
                return NumberFormatInfo.InvariantInfo;
            var format = new NumberFormatInfo();
            foreach (var field in NeoStorablePayloads.NumberFormatFields)
                field.Restore(format, payload[field.Key]!);
            return payload.Value<bool>(NeoStorablePayloads.ReadOnlyKey) ? NumberFormatInfo.ReadOnly(format) : format;
        }

        // ------------------------------------------------------------------
        // Built-in comparers (§1.3, §12.1, §14).
        // ------------------------------------------------------------------

        private static readonly ConcurrentDictionary<Type, bool> comparerClrTypes = new();
        private static readonly ConditionalWeakTable<NeoClient, ConditionalWeakTable<object, NSGetterEvaluator.NeoBuiltInComparer>> importedComparers = new();

        private static bool IsComparer(object value) => value is NeoReferenceEqualityComparer or NeoScriptComparer or NSGetterEvaluator.NeoBuiltInComparer
            || comparerClrTypes.GetOrAdd(value.GetType(), type =>
            {
                foreach (Type contract in type.GetInterfaces())
                    if (contract.IsGenericType && (contract.GetGenericTypeDefinition() == typeof(IEqualityComparer<>)
                        || contract.GetGenericTypeDefinition() == typeof(IComparer<>)))
                        return true;
                return false;
            });

        private static JObject ComparerPayload(NeoClient client, string name, object value)
        {
            value = NSGetterEvaluator.UnwrapHostComparer(value, client)!;
            if (value is NSGetterEvaluator.NeoBuiltInComparer builtIn)
                return builtIn.StoredPayload();
            if (value is NeoReferenceEqualityComparer)
                return Comparer(NeoBuiltInComparerKind.ReferenceEquality, NeoComparerFamilyKind.Equality, null);
            if (value is NeoScriptComparer script)
            {
                NeoStorablePayloads.ValidateBuiltInComparer(script.Payload, $"Object field '{name}' comparer");
                return (JObject)script.Payload.DeepClone();
            }
            Type type = value.GetType();
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(NeoSetEqualityComparer<>))
                return Comparer(NeoBuiltInComparerKind.SetEquality, NeoComparerFamilyKind.Equality, ComparerArgument(client, name, type.GetGenericArguments()[0]));
            foreach (Type contract in type.GetInterfaces())
            {
                if (!contract.IsGenericType)
                    continue;
                Type definition = contract.GetGenericTypeDefinition();
                bool equality = definition == typeof(IEqualityComparer<>);
                if (!equality && definition != typeof(IComparer<>))
                    continue;
                Type argument = contract.GetGenericArguments()[0];
                Type system = (equality ? typeof(EqualityComparer<>) : typeof(Comparer<>)).MakeGenericType(argument);
                if (ReferenceEquals(system.GetProperty("Default")!.GetValue(null), value))
                {
                    return Comparer(
                        NeoBuiltInComparerKind.Default,
                        equality ? NeoComparerFamilyKind.Equality : NeoComparerFamilyKind.Comparison,
                        ComparerArgument(client, name, argument));
                }
            }
            throw new NotSupportedException(
                $"Object field '{name}' can't store the C# comparer {CSharpTypeName(type)}; it stores only built-in comparers and comparers read from Neo data.");
        }

        private static TypeBinding ComparerArgument(NeoClient client, string name, Type argument) =>
            BindingOfClr(client, argument) is TypeBinding { Kind: TypeBindingKind.Closed } binding
                ? Erased(binding)
                : throw new NotSupportedException($"Object field '{name}' can't store a comparer of {CSharpTypeName(argument)}, which has no NeoScript type.");

        private static JObject Comparer(NeoBuiltInComparerKind kind, NeoComparerFamilyKind family, TypeBinding? type)
        {
            var payload = new JObject { ["comparer"] = (int)kind, ["family"] = (int)family };
            if (type is not null)
                payload["type"] = JObject.FromObject(type);
            return payload;
        }

        /// <summary>The system class a comparer payload came from, bound to its argument (§1.3).</summary>
        private static TypeBinding ComparerType(NeoClient client, string name, JObject payload)
        {
            var kind = (NeoBuiltInComparerKind)payload.Value<int>("comparer");
            var family = (NeoComparerFamilyKind)payload.Value<int>("family");
            string className = kind == NeoBuiltInComparerKind.ReferenceEquality
                ? NeoSystemComparerClasses.ReferenceEqualityComparer
                : family == NeoComparerFamilyKind.Equality
                    ? NeoSystemComparerClasses.EqualityComparer
                    : NeoSystemComparerClasses.Comparer;
            NeoSchemaClass? system = null;
            foreach (NeoSchemaClass candidate in client.ProjectDataForRuntime.classes.Values)
            {
                if (NeoSystemComparerClasses.NameOf(candidate.id) == className)
                {
                    system = candidate;
                    break;
                }
            }
            if (system is null)
                throw new NotSupportedException($"Object field '{name}' can't store a {className}: the project declares no {className} class.");
            var head = new TypeHead(MemberKind.Class, true, classId: system.id);
            if (kind == NeoBuiltInComparerKind.ReferenceEquality)
                return TypeBinding.Closed(head);
            TypeBinding argument = TypeBindings.Read((JObject)payload["type"]!, $"Object field '{name}' comparer type");
            if (kind == NeoBuiltInComparerKind.SetEquality)
                argument = TypeBinding.Closed(new TypeHead(MemberKind.Set, true), new Dictionary<string, TypeBinding>(StringComparer.Ordinal) { ["0"] = argument });
            return TypeBinding.Closed(head, new Dictionary<string, TypeBinding>(StringComparer.Ordinal) { [system.genericParams![0].id] = argument });
        }

        private static object ReadComparer(NeoClient client, NeoMember node, MemberValue row)
        {
            if (row is not PayloadMemberValue { value: JObject payload })
                throw new InvalidOperationException($"Object field '{node.member.name}' holds value '{row.id}', which isn't a comparer payload.");
            var context = client.RentDirectFunctionContext(node.ownership);
            try
            {
                return NSGetterEvaluator.ExportBuiltInComparer(NSGetterEvaluator.ReadBuiltInComparer(payload, context), context);
            }
            finally
            {
                client.ReturnDirectFunctionContext(context, null);
            }
        }

        // ------------------------------------------------------------------
        // Reading a box (§14).
        // ------------------------------------------------------------------

        /// <summary>
        /// The C# object a box row reads as, the same one for the rest of the
        /// run. A node that can't write the slot reads a writable culture or
        /// number format as a read-only copy (see <see cref="ReadOnlyCopy"/>).
        /// </summary>
        internal static object? ReadBox(NeoClient client, NeoMember node, MemberValue row, TypeBinding valueType, bool writable)
        {
            if (!writable && readOnlyRowBoxes.TryGetValue(row, out object? readOnly))
                return readOnly;
            if (rowBoxes.TryGetValue(row, out object? cached))
                return writable ? cached : Remember(row, cached, false);
            object? box = ReadNewBox(client, node, row, valueType, writable);
            return box is null ? null : Remember(row, box, writable);
        }

        // Read-only views have stable slot identity without becoming the row's
        // live writable payload or replacing a writable reader's instance.
        private static object Remember(MemberValue row, object box, bool writable)
        {
            object read = writable ? box : ReadOnlyCopy(box);
            if (ReferenceEquals(read, box))
                RememberBox(row, box);
            else
            {
                readOnlyRowBoxes.Remove(row);
                readOnlyRowBoxes.Add(row, read);
            }
            return read;
        }

        /// <summary>Caches <paramref name="box"/> as what <paramref name="row"/> reads as.</summary>
        internal static void RememberBox(MemberValue row, object box)
        {
            readOnlyRowBoxes.Remove(row);
            // An evaluator box is the evaluator's own; C# reads the row afresh.
            if (box is NeoBox written)
            {
                NeoBox.Remember(row, written);
                return;
            }
            rowBoxes.Remove(row);
            rowBoxes.Add(row, box);
            // C#'s writes to a stored culture or number format persist through the slot (§12.1).
            if (row is PayloadMemberValue payload && box is CultureInfo or NumberFormatInfo)
            {
                payload.live = box;
                NSGetterEvaluator.TrackGlobalizationPayload(payload, box);
            }
        }

        private static object? ReadNewBox(NeoClient client, NeoMember node, MemberValue row, TypeBinding valueType, bool writable)
        {
            NeoBoxForm form = client.TypeRules.Box(valueType);
            switch (form.Kind)
            {
                case NeoBoxFormKind.Identity:
                    return new object();
                case NeoBoxFormKind.Comparer:
                    return ReadComparer(client, node, row);
                case NeoBoxFormKind.Member:
                    break;
                default:
                    throw new InvalidOperationException($"Object field '{node.member.name}' holds value '{row.id}': {form.Invalid}");
            }
            Member held = form.Member!;
            if (held is ObjectMember { objectType: NeoObjectTypeKind declared })
                return ReadDeclaredPayload(client, declared, row, node.member.name);
            if (IsCollectionMember(held) || held is DelegateMember || held is LookupMember)
                return ReadNodeBox(client, node, row, held, valueType, writable);
            Type type = BoxClrType(client, valueType)
                ?? throw new NotSupportedException(
                    $"Object field '{node.member.name}' holds a '{NeoTypeNames.Of(valueType, client.ProjectDataForRuntime)}' box, which has no C# type in this project.");
            NSGetterEvaluator.Context context = client.RentDirectFunctionContext(node.ownership);
            object? unwrapped = null;
            try
            {
                unwrapped = NSGetterEvaluator.ResolveHostCollection(
                    NSGetterEvaluator.UnwrapRow(row, context, node.ownership, held), context);
                return unwrapped is null ? null : ConvertTypeArgument(client, unwrapped, type, null, null, null);
            }
            finally
            {
                client.ReturnDirectFunctionContext(context, unwrapped);
            }
        }

        internal static object? ImportClrComparer(object? value, NSGetterEvaluator.Context context)
        {
            if (value is null || value is INeoValueReference or NSGetterEvaluator.NeoBuiltInComparer || !IsComparer(value))
                return value;
            var table = importedComparers.GetOrCreateValue(context.client);
            if (table.TryGetValue(value, out var cached))
                return cached;
            return Import(value, context);

            static object Import(object value, NSGetterEvaluator.Context input) =>
                importedComparers.GetOrCreateValue(input.client).GetValue(value, comparer =>
                    NSGetterEvaluator.ReadBuiltInComparer(ComparerPayload(input.client, "argument", comparer), input));
        }

        internal static object? GeneratedResult(object? value, TypeInfo type, NSGetterEvaluator.Context context)
        {
            value = NSGetterEvaluator.ResolveHostCollection(value, context);
            if (NSGetterEvaluator.UnwrapComparer(value) is { } comparer)
                return NSGetterEvaluator.ExportBuiltInComparer(comparer, context);
            if (value is NeoBox box)
                return ConvertBox(context.client, box, null, null, null, context);
            if (value is NeoTypeValue represented)
                return ClrTypeOf(context.client, represented.Binding)
                    ?? throw new InvalidOperationException("The returned Type has no generated CLR type.");
            string? interfaceId = type switch
            {
                InterfaceTypeInfo contract => contract.interfaceId,
                FunctionArgumentTypeInfo argument => argument.interfaceId,
                _ => null,
            };
            // User-interface results still use the generated resolver, which
            // can construct generic wrappers absent from the class factory table.
            bool projectsClass = type.type == MemberKind.Object || interfaceId is not null && NeoPrimitiveIntrinsics.IsSystemInterface(interfaceId);
            if (projectsClass && value is NeoScriptObject temporary)
                return context.client.ResolveDetachedGeneratedClassValue(temporary);
            if (projectsClass && value is not null && NSGetterEvaluator.IsRowRecord(value, context)
                && NSGetterEvaluator.ConstructorReferenceOf(value, context) is { valueId: { } id } reference)
                return context.client.ResolveRegisteredGeneratedClassValue(id, reference.ownership ?? context.valueOwnership)
                    ?? throw new InvalidOperationException("The returned class value has no generated CLR factory.");
            return value;
        }

        /// <summary>
        /// A C# value passed to a NeoScript <c>object</c> parameter (§14), as
        /// the evaluator holds it: a <c>Type</c> as its <c>Type</c> value, a
        /// value of a NeoScript value type or a string as a box of its
        /// normalized payload, and <c>new object()</c> as its one identity
        /// box. A class value, a collection or an evaluator value passes
        /// through.
        /// </summary>
        internal static object BoxClrArgument(
            NeoClient client,
            NeoValueOwnership ownership,
            object value,
            NSGetterEvaluator.Context ctx,
            in NeoScriptValueMarshaller.ValueSubject subject)
        {
            if (value is Type type)
            {
                return NeoTypeValue.Of(BindingOfClr(client, type)
                    ?? throw new NotSupportedException($"{subject} is typeof({CSharpTypeName(type)}), which names no NeoScript type."));
            }
            ClrBoxIdentities identities = clrBoxIdentities.GetOrCreateValue(client);
            if (identities.ToNeo.TryGetValue(value, out var cached))
                return cached;
            if (value is INeoCollectionView { CollectionNode: { value: { } row } node })
            {
                TypeBinding held = row.valueType ?? Erased(NeoTypeBindings.FromTypeInfo(NeoTypeRules.Declared(
                    NeoNSFunctionRuntime.TypeInfoFromBindingMember(client, node.member, NodeEnv(client, node),
                        new HashSet<string>(StringComparer.Ordinal), NeoNSFunctionRuntime.BindingTypeProjection.Stored))));
                object payload = NSGetterEvaluator.UnwrapRow(row, ctx, node.ownership, node.member)!;
                NeoBox collectionBox = payload as NeoBox ?? NeoBox.Of(held, payload);
                identities.ToNeo.Add(value, collectionBox);
                identities.ToClr.GetValue(collectionBox, _ => value);
                return collectionBox;
            }
            // An evaluator number is already NeoScript's; C# has no double to box.
            if (value is double || value.GetType() != typeof(object) && value is not (string or ValueType))
                return value;
            NeoBox box;
            if (value.GetType() == typeof(object))
                box = NeoBox.NewObject();
            else
            {
                TypeBinding valueType = HeldType(client, subject.ToString(), value);
                object? payload = NeoScriptValueMarshaller.Normalize(client, ownership, value, NeoTypeBindings.ToTypeInfo(valueType), ctx, subject);
                box = NeoBox.Of(valueType, payload!);
            }
            identities.ToNeo.Add(value, box);
            identities.ToClr.Add(box, value);
            return box;
        }

        /// <summary>The C# value a NeoScript box holds: <c>new object()</c>, or its payload as its held type's C# type.</summary>
        private static object ConvertBox(
            NeoClient client,
            NeoBox box,
            IReadOnlyDictionary<string, ReadOnlyClassFactory>? readOnlyFactories,
            IReadOnlyDictionary<string, WritableClassFactory>? savedFactories,
            InterfaceResolver? interfaceResolver,
            NSGetterEvaluator.Context? context = null)
        {
            ClrBoxIdentities identities = clrBoxIdentities.GetOrCreateValue(client);
            if (identities.ToClr.TryGetValue(box, out var cached))
                return cached;
            object converted;
            if (box.Payload is null)
                converted = new object();
            else if (box.ValueType.Head!.Type is MemberKind.List or MemberKind.Set or MemberKind.Dictionary)
            {
                bool rented = context is null;
                context ??= client.RentDirectFunctionContext(NeoValueOwnership.Session);
                try
                {
                    var reference = NSGetterEvaluator.FindRowReference(box, context)
                        ?? NSGetterEvaluator.FindRowReference(box.Payload, context);
                    if (reference is not null && client.TryGetReplayReference(reference.valueId, out var row, reference.ownership))
                    {
                        Member held = client.TypeRules.Box(box.ValueType).Member!;
                        NeoMember node = NeoMember.CreateWritable(client, held, row.id, reference.ownership);
                        bool writable = reference.ownership != NeoValueOwnership.Asset;
                        converted = row.valueType is not null
                            ? ReadBox(client, node, row, box.ValueType, writable)!
                            : ReadNodeBox(client, node, row, held, box.ValueType, writable)!;
                    }
                    else
                    {
                        Type projection = TupleElementType(client, box.ValueType)
                            ?? throw new NotSupportedException("The collection box has no C# collection projection.");
                        object payload = NSGetterEvaluator.ResolveHostCollection(box.Payload, context)!;
                        converted = ConvertTypeArgument(client, payload, projection, readOnlyFactories, savedFactories, interfaceResolver)!;
                    }
                }
                finally
                {
                    if (rented)
                        client.ReturnDirectFunctionContext(context, box.Payload);
                }
            }
            else
            {
                Type type = BoxClrType(client, box.ValueType)
                    ?? throw new NotSupportedException(
                        $"A '{NeoTypeNames.Of(box.ValueType, client.ProjectDataForRuntime)}' box has no C# type in this project.");
                converted = ConvertTypeArgument(client, box.Payload, type, readOnlyFactories, savedFactories, interfaceResolver)!;
            }
            identities.ToClr.Add(box, converted);
            identities.ToNeo.GetValue(converted, _ => box);
            return converted;
        }

        /// <summary>Whether a tuple holds an <c>object</c> element, directly or in a nested tuple.</summary>
        internal static bool HoldsObjectElement(NeoClient client, TupleMember tuple)
        {
            foreach (string id in tuple.elementMemberIds)
            {
                if (!client.TryGetMember(id, out Member? element))
                    continue;
                if (element is ObjectMember || element is TupleMember nested && HoldsObjectElement(client, nested))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// A stored tuple holding an <c>object</c> element (§1.3), read
        /// element by element: an <c>object</c> element reads as its box,
        /// as a field does, and any other element as the evaluator reads it.
        /// </summary>
        internal static object? ReadObjectTuple(NeoClient client, TupleMember tuple, ArrayMemberValue? row, NeoValueOwnership ownership, Type projection)
        {
            if (row?.value is not { } ids)
                return null;
            Type type = Nullable.GetUnderlyingType(projection) ?? projection;
            var projector = TupleProjectorFor(type);
            if (projector.Arity != ids.Length || tuple.elementMemberIds.Length != ids.Length)
                throw new NeoTypeArgumentException($"Tuple member '{tuple.name}' has {ids.Length} elements, so it can't convert to {CSharpTypeName(projection)}.");
            return projector.ReadStored(new StoredTuple(client, tuple, ids, ownership));
        }

        // The same per-type projector constructs both evaluator and stored tuples.
        // Reading straight into its typed slots avoids an object[] and a constructor lookup per row.
        private readonly struct StoredTuple
        {
            private readonly NeoClient client;
            private readonly TupleMember tuple;
            private readonly string[] ids;
            private readonly NeoValueOwnership ownership;

            internal StoredTuple(NeoClient client, TupleMember tuple, string[] ids, NeoValueOwnership ownership)
            {
                this.client = client;
                this.tuple = tuple;
                this.ids = ids;
                this.ownership = ownership;
            }

            internal T At<T>(int index)
            {
                if (!client.TryGetMember(tuple.elementMemberIds[index], out Member? element))
                    throw new InvalidOperationException($"Tuple member '{tuple.name}' element {index + 1} has no member descriptor.");
                var value = ReadTupleElement(client, element, ids[index], ownership, typeof(T));
                return value is null ? default! : (T)value;
            }
        }

        private static object? ReadTupleElement(NeoClient client, Member element, string id, NeoValueOwnership ownership, Type type)
        {
            NeoMember node = NeoMember.CreateWritable(client, element, id, ownership);
            if (node is NeoMemberObject held)
                return held.ReadObject();
            if (node is NeoMemberTuple { member: var tuple } nested && HoldsObjectElement(client, tuple))
                return ReadObjectTuple(client, tuple, nested.value as ArrayMemberValue, ownership, type);
            if (node.value is not MemberValue row)
                return null;
            NSGetterEvaluator.Context context = client.RentDirectFunctionContext(ownership);
            object? unwrapped = null;
            try
            {
                unwrapped = NSGetterEvaluator.ResolveHostCollection(NSGetterEvaluator.UnwrapRow(row, context, ownership, element), context);
                return unwrapped is null ? null : ConvertTypeArgument(client, unwrapped, type, null, null, null);
            }
            finally
            {
                client.ReturnDirectFunctionContext(context, unwrapped);
            }
        }

        /// <summary>
        /// A box whose C# value is a view over its row: a collection, a
        /// delegate or a slot reference, read through the codec a field of
        /// the held type uses.
        /// </summary>
        private static object? ReadNodeBox(NeoClient client, NeoMember node, MemberValue row, Member held, TypeBinding valueType, bool writable)
        {
            NeoMember payloadNode = NeoMember.CreateWritable(client, held, row.id, node.ownership);
            // Class references project the selected class itself. Only scalar
            // references use a NeoReference<T> handle.
            if (valueType.Head!.Type == MemberKind.Reference && valueType.At(0).Head!.Type == MemberKind.Class
                && payloadNode is NeoMemberLookup lookup)
            {
                if (lookup.GetFirstSelected() is not NeoMemberClass { value: not null } selected)
                    return null;
                return client.ResolveRegisteredGeneratedClassValue(selected.value.id, selected.ownership);
            }
            object? box;
            if (held is DelegateMember)
            {
                Type delegateType = ClrTypeOf(client, valueType)
                    ?? throw new NotSupportedException(
                        $"Object field '{node.member.name}' holds a '{NeoTypeNames.Of(valueType, client.ProjectDataForRuntime)}' box, which has no C# type in this project.");
                if (!delegateBinders.TryGetValue(delegateType, out var bind))
                    bind = BindPatchedDelegate(delegateType);
                box = bind((NeoMemberDelegate)payloadNode, client);
            }
            else
            {
                BoxView view = FindBoxView(client, valueType, held, writable)
                    ?? throw new NotSupportedException(
                        $"Object field '{node.member.name}' has no registered projection for '{NeoTypeNames.Of(valueType, client.ProjectDataForRuntime)}'.");
                box = view.Read(client, held, payloadNode);
            }
            if (box is not null && !box.GetType().IsValueType)
            {
                heldTypes.Remove(box);
                heldTypes.Add(box, valueType);
            }
            return box;
        }

        private static object? ReadThroughCodec<T>(NeoClient client, Member held, NeoMember node) =>
            NeoGenericBindings.ResolveForMember<T>(client, held, node).Read(node);

        /// <summary>Registers the typed Bind overload used when a stored object holds a NeoDelegate.</summary>
        public static void RegisterDelegate<TDelegate, TResult>(Func<NeoMemberDelegate, Func<object?, TResult>, TDelegate> bind)
            where TDelegate : Delegate =>
            delegateBinders[typeof(TDelegate)] = (node, client) => bind(node, DelegateResultConverter<TResult>(client));

        private static Func<object?, TResult> DelegateResultConverter<TResult>(NeoClient client) =>
            result => TryConvertValue<TResult>(client, result, null, null, out TResult converted)
                ? converted
                : throw new NeoTypeArgumentException($"A NeoDelegate result can't convert to {CSharpTypeName(typeof(TResult))}.");

        /// <summary>
        /// The SDK view a collection or reference box reads as: the type a
        /// field of the held type projects, writable when the slot is.
        /// </summary>
        private static BoxView? FindBoxView(NeoClient client, TypeBinding binding, Member held, bool writable)
        {
            BoxView? Resolve(Type family, Type? entry, Type? key = null)
            {
                if (entry is null)
                    return null;
                return CollectionView(family, entry, key, writable);
            }

            switch (binding.Head!.Type)
            {
                case MemberKind.List:
                    return Resolve(typeof(NeoList<>), EntryType(client, binding.At(0), writable));
                case MemberKind.Set:
                    TypeBinding element = binding.At(0);
                    if (held is DialogueLookupMember)
                        return writable ? BoxView.For<NeoDialogueReferenceSet>() : BoxView.For<NeoReadOnlyDialogueReferenceSet>();
                    if (held is EnumMember)
                        return Resolve(typeof(NeoEnumSet<>), ClrTypeOf(client, element));
                    return Resolve(held is LookupMember ? typeof(NeoLookupSet<>) : typeof(NeoSet<>), EntryType(client, element, writable));
                case MemberKind.Dictionary:
                    Type? value = EntryType(client, binding.At(1), writable);
                    TypeBinding key = binding.At(0);
                    return key.Head!.Type == MemberKind.String
                        ? Resolve(typeof(NeoDictionary<>), value)
                        : Resolve(typeof(NeoDictionary<,>), value, ClrTypeOf(client, key));
                case MemberKind.Reference:
                    return Resolve(typeof(NeoReference<>), ClrTypeOf(client, binding.At(0)));
                default:
                    return null;
            }
        }

        /// <summary>The C# type a collection entry of <paramref name="binding"/> reads as.</summary>
        private static Type? EntryType(NeoClient client, TypeBinding binding, bool writable)
        {
            TypeHead head = binding.Head!;
            switch (head.Type)
            {
                case MemberKind.List:
                case MemberKind.Set:
                case MemberKind.Dictionary:
                    return FindBoxView(client, binding, client.TypeRules.Box(binding).Member!, writable)?.Type;
                case MemberKind.Reference:
                    {
                        TypeBinding target = binding.At(0);
                        if (target.Head!.Type is MemberKind.Class)
                            return ClrTypeOf(client, target);
                        return FindBoxView(client, binding, client.TypeRules.Box(binding).Member!, writable)?.Type;
                    }
                default:
                    return BoxClrType(client, binding);
            }
        }

        /// <summary>The C# type a scalar or tuple box converts to, or null.</summary>
        private static Type? BoxClrType(NeoClient client, TypeBinding binding)
        {
            var cache = ClrTypeCache(client).Boxes;
            if (!cache.TryGetValue(binding, out var result))
                cache[binding] = result = ResolveBoxClrType(client, binding);
            return result;
        }

        private static Type? ResolveBoxClrType(NeoClient client, TypeBinding binding)
        {
            if (binding.Kind != TypeBindingKind.Closed)
                return null;
            TypeHead head = binding.Head!;
            switch (head.Type)
            {
                case MemberKind.List:
                case MemberKind.Set:
                case MemberKind.Dictionary:
                case MemberKind.NSDelegate:
                case MemberKind.NSAction:
                case MemberKind.Reference:
                    return null;
                case MemberKind.Tuple:
                    {
                        int arity = binding.Bindings?.Count ?? 0;
                        if (arity < 1)
                            return null;
                        var elements = new Type[arity];
                        for (int index = 0; index < arity; index++)
                        {
                            if (TupleElementType(client, binding.At(index)) is not Type element)
                                return null;
                            elements[index] = element;
                        }
                        Type tuple = ConstructClrTuple(elements);
                        return head.Required ? tuple : typeof(Nullable<>).MakeGenericType(tuple);
                    }
                default:
                    return ClrTypeOf(client, binding);
            }
        }

        /// <summary>A boxed tuple's element: a collection reads as its read-only snapshot.</summary>
        private static Type? TupleElementType(NeoClient client, TypeBinding element)
        {
            switch (element.Head!.Type)
            {
                case MemberKind.List:
                    return EntryType(client, element.At(0), false) is Type entry ? typeof(IReadOnlyList<>).MakeGenericType(entry) : null;
                case MemberKind.Set:
                    return EntryType(client, element.At(0), false) is Type member ? typeof(INeoReadOnlySet<>).MakeGenericType(member) : null;
                case MemberKind.Dictionary:
                    return element.At(0).Head!.Type == MemberKind.String && EntryType(client, element.At(1), false) is Type value
                        ? typeof(IReadOnlyDictionary<,>).MakeGenericType(typeof(string), value)
                        : null;
                default:
                    return BoxClrType(client, element);
            }
        }

        // ------------------------------------------------------------------
        // NeoScript types and C# types (§14: "NeoScript Type values map to
        // the generated or CLR type, and back").
        // ------------------------------------------------------------------

        private static readonly (Type type, MemberKind kind)[] leafTypes =
        {
            (typeof(int), MemberKind.Int),
            (typeof(float), MemberKind.Float),
            (typeof(decimal), MemberKind.Decimal),
            (typeof(bool), MemberKind.Bool),
            (typeof(string), MemberKind.String),
            (typeof(Vector2), MemberKind.Vector2),
            (typeof(Vector2Int), MemberKind.Vector2Int),
            (typeof(Vector3), MemberKind.Vector3),
            (typeof(Vector3Int), MemberKind.Vector3Int),
            (typeof(Color), MemberKind.Color),
            (typeof(Sprite), MemberKind.Sprite),
            (typeof(AudioClip), MemberKind.Audio),
            (typeof(NeoDialogueReference), MemberKind.DialogueLookup),
        };

        private static readonly (Type type, NeoObjectTypeKind? objectType)[] objectTypes =
        {
            (typeof(object), null),
            (typeof(ValueType), NeoObjectTypeKind.ValueType),
            (typeof(System.Enum), NeoObjectTypeKind.Enum),
            (typeof(Type), NeoObjectTypeKind.Type),
            (typeof(CultureInfo), NeoObjectTypeKind.CultureInfo),
            (typeof(NumberFormatInfo), NeoObjectTypeKind.NumberFormatInfo),
        };

        private static readonly Type[] valueTupleDefinitions =
        {
            typeof(ValueTuple<>),
            typeof(ValueTuple<,>),
            typeof(ValueTuple<,,>),
            typeof(ValueTuple<,,,>),
            typeof(ValueTuple<,,,,>),
            typeof(ValueTuple<,,,,,>),
            typeof(ValueTuple<,,,,,,>),
            typeof(ValueTuple<,,,,,,,>),
        };

        private static Type ConstructClrTuple(Type[] elements, int offset = 0)
        {
            int count = elements.Length - offset;
            int direct = Math.Min(count, 7);
            var arguments = new Type[count <= 7 ? count : 8];
            Array.Copy(elements, offset, arguments, 0, direct);
            if (count > 7)
                arguments[7] = ConstructClrTuple(elements, offset + 7);
            return valueTupleDefinitions[arguments.Length - 1].MakeGenericType(arguments);
        }

        private static readonly Type[] delegateDefinitions =
        {
            typeof(NeoDelegate<>),
            typeof(NeoDelegate<,>),
            typeof(NeoDelegate<,,>),
            typeof(NeoDelegate<,,,>),
            typeof(NeoDelegate<,,,,>),
            typeof(NeoDelegate<,,,,,>),
            typeof(NeoDelegate<,,,,,,>),
            typeof(NeoDelegate<,,,,,,,>),
            typeof(NeoDelegate<,,,,,,,,>),
            typeof(NeoDelegate<,,,,,,,,,>),
            typeof(NeoDelegate<,,,,,,,,,,>),
            typeof(NeoDelegate<,,,,,,,,,,,>),
            typeof(NeoDelegate<,,,,,,,,,,,,>),
            typeof(NeoDelegate<,,,,,,,,,,,,,>),
            typeof(NeoDelegate<,,,,,,,,,,,,,,>),
            typeof(NeoDelegate<,,,,,,,,,,,,,,,>),
            typeof(NeoDelegate<,,,,,,,,,,,,,,,,>),
        };

        /// <summary>
        /// The NeoScript type a C# type names: closed, a generic definition,
        /// or one of a definition's parameters. A C# list, set or dictionary
        /// type, and the SDK's views of them, name <c>List</c>, <c>Set</c>
        /// and <c>Dictionary</c>. Null when it names none.
        /// </summary>
        internal static TypeBinding? BindingOfClr(NeoClient client, Type type)
        {
            var cache = ClrTypeCache(client).Bindings;
            if (!cache.TryGetValue(type, out var result))
                cache[type] = result = ResolveBindingOfClr(client, type);
            return result;
        }

        private static TypeBinding? ResolveBindingOfClr(NeoClient client, Type type)
        {
            if (type.IsGenericParameter)
                return ParameterOfClr(client, type);
            foreach ((Type clr, NeoObjectTypeKind? objectType) in objectTypes)
            {
                if (clr == type)
                    return TypeBinding.Closed(new TypeHead(MemberKind.Object, true, objectType: objectType));
            }
            foreach ((Type clr, MemberKind kind) in leafTypes)
            {
                if (clr == type)
                    return TypeBinding.Closed(new TypeHead(kind, true));
            }
            if (type == typeof(NeoReferenceEqualityComparer))
                return SystemComparer(client, NeoSystemComparerClasses.ReferenceEqualityComparer, null);
            if (Nullable.GetUnderlyingType(type) is Type underlying)
                return BindingOfClr(client, underlying) is TypeBinding { Kind: TypeBindingKind.Closed } value ? value.WithRequired(false) : null;
            if (type.IsGenericTypeDefinition)
                return DefinitionOfClr(client, type) is TypeDefinition definition ? TypeBinding.OfDefinition(definition) : null;
            if (client.TypeArguments.TryGetId(type, out MemberKind registered, out string id))
                return TypeBinding.Closed(Declared(registered, id));
            if (!type.IsGenericType)
                return null;
            Type owner = type.GetGenericTypeDefinition();
            Type[] arguments = type.GetGenericArguments();
            var bound = new TypeBinding[arguments.Length];
            for (int index = 0; index < arguments.Length; index++)
            {
                if (BindingOfClr(client, arguments[index]) is not TypeBinding argument)
                    return null;
                bound[index] = argument;
            }
            if (owner == typeof(ValueTuple<,,,,,,,>))
            {
                if (bound[7].Head?.Type != MemberKind.Tuple || bound[7].Bindings is null)
                    return null;
                var flattened = new TypeBinding[7 + bound[7].Bindings!.Count];
                Array.Copy(bound, flattened, 7);
                for (int index = 7; index < flattened.Length; index++)
                    flattened[index] = bound[7].At(index - 7);
                return Positional(MemberKind.Tuple, flattened);
            }
            if (owner == typeof(NeoDictionary<>) || owner == typeof(NeoReadOnlyDictionary<>))
                return Positional(MemberKind.Dictionary, TypeBinding.Closed(new TypeHead(MemberKind.String, true)), bound[0]);
            if (owner == typeof(EqualityComparer<>))
                return SystemComparer(client, NeoSystemComparerClasses.EqualityComparer, bound[0]);
            if (owner == typeof(Comparer<>))
                return SystemComparer(client, NeoSystemComparerClasses.Comparer, bound[0]);
            if (DefinitionOfClr(client, owner) is not TypeDefinition defined)
                return null;
            if (defined.Type is MemberKind.Class or MemberKind.Interface)
            {
                List<GenericParamDeclaration> parameters = DeclaredParameters(client, defined)!;
                var declared = new Dictionary<string, TypeBinding>(arguments.Length, StringComparer.Ordinal);
                for (int index = 0; index < arguments.Length; index++)
                    declared[parameters[index].id] = bound[index];
                return TypeBinding.Closed(Declared(defined.Type, (defined.ClassId ?? defined.InterfaceId)!), declared);
            }
            return Positional(defined.Type, bound);
        }

        private static TypeHead Declared(MemberKind kind, string id) => kind switch
        {
            MemberKind.Enum => new TypeHead(MemberKind.Enum, true, enumId: id),
            MemberKind.Interface => new TypeHead(MemberKind.Interface, true, interfaceId: id),
            _ => new TypeHead(MemberKind.Class, true, classId: id),
        };

        private static TypeBinding Positional(MemberKind kind, params TypeBinding[] arguments)
        {
            var positions = new Dictionary<string, TypeBinding>(arguments.Length, StringComparer.Ordinal);
            for (int index = 0; index < arguments.Length; index++)
                positions[index.ToString(CultureInfo.InvariantCulture)] = arguments[index];
            return TypeBinding.Closed(new TypeHead(kind, true), positions);
        }

        private static TypeBinding? SystemComparer(NeoClient client, string name, TypeBinding? argument)
        {
            foreach (NeoSchemaClass candidate in client.ProjectDataForRuntime.classes.Values)
            {
                if (NeoSystemComparerClasses.NameOf(candidate.id) != name)
                    continue;
                var head = new TypeHead(MemberKind.Class, true, classId: candidate.id);
                return argument is null
                    ? TypeBinding.Closed(head)
                    : TypeBinding.Closed(head, new Dictionary<string, TypeBinding>(StringComparer.Ordinal) { [candidate.genericParams![0].id] = argument });
            }
            return null;
        }

        /// <summary>The NeoScript definition a C# generic definition names, or null.</summary>
        private static TypeDefinition? DefinitionOfClr(NeoClient client, Type definition)
        {
            if (definition == typeof(Nullable<>))
                return new TypeDefinition(MemberKind.Unknown, nullable: true);
            if (definition == typeof(List<>) || definition == typeof(NeoList<>) || definition == typeof(NeoReadOnlyList<>))
                return new TypeDefinition(MemberKind.List);
            if (definition == typeof(HashSet<>) || definition == typeof(NeoSet<>) || definition == typeof(NeoReadOnlySet<>)
                || definition == typeof(NeoEnumSet<>) || definition == typeof(NeoReadOnlyEnumSet<>))
                return new TypeDefinition(MemberKind.Set);
            if (definition == typeof(Dictionary<,>) || definition == typeof(NeoDictionary<,>) || definition == typeof(NeoReadOnlyDictionary<,>))
                return new TypeDefinition(MemberKind.Dictionary);
            if (definition == typeof(NeoReference<>))
                return new TypeDefinition(MemberKind.Reference);
            int tuple = Array.IndexOf(valueTupleDefinitions, definition);
            if (tuple >= 0)
                return new TypeDefinition(MemberKind.Tuple, arity: tuple + 1);
            int callable = Array.IndexOf(delegateDefinitions, definition);
            if (callable >= 0)
                return new TypeDefinition(MemberKind.NSDelegate, arity: callable + 1);
            if (!client.TypeArguments.TryGetId(definition, out MemberKind kind, out string id))
                return null;
            return kind == MemberKind.Interface
                ? new TypeDefinition(MemberKind.Interface, interfaceId: id)
                : new TypeDefinition(MemberKind.Class, classId: id);
        }

        private static TypeBinding? ParameterOfClr(NeoClient client, Type parameter)
        {
            if (parameter.DeclaringMethod is not null || parameter.DeclaringType is not Type owner)
                return null;
            if (DefinitionOfClr(client, owner) is not TypeDefinition definition)
                return null;
            int position = parameter.GenericParameterPosition;
            string param = DeclaredParameters(client, definition) is { } parameters
                ? parameters[position].id
                : position.ToString(CultureInfo.InvariantCulture);
            return TypeBinding.Open(definition, param);
        }

        private static List<GenericParamDeclaration>? DeclaredParameters(NeoClient client, TypeDefinition definition)
        {
            if (definition.Type == MemberKind.Class && client.TryGetClass(definition.ClassId!, out NeoSchemaClass? schemaClass))
                return schemaClass.genericParams;
            if (definition.Type == MemberKind.Interface && client.TryGetInterface(definition.InterfaceId!, out Interface? record))
                return record.genericParams;
            return null;
        }

        /// <summary>The C# type a NeoScript type maps to, the inverse of <see cref="BindingOfClr"/>, or null.</summary>
        private sealed class ClrTypes
        {
            internal object? Schema;
            internal int Registration = -1;
            internal readonly Dictionary<TypeBinding, Type?> Values = new();
            internal readonly Dictionary<TypeBinding, Type?> Boxes = new();
            internal readonly Dictionary<Type, TypeBinding?> Bindings = new();
        }
        private static readonly ConditionalWeakTable<NeoClient, ClrTypes> clrTypes = new();

        private static ClrTypes ClrTypeCache(NeoClient client)
        {
            var cache = clrTypes.GetOrCreateValue(client);
            if (!ReferenceEquals(cache.Schema, client.SchemaResolution) || cache.Registration != client.TypeArguments.RegistrationRevision)
            {
                cache.Schema = client.SchemaResolution;
                cache.Registration = client.TypeArguments.RegistrationRevision;
                cache.Values.Clear();
                cache.Boxes.Clear();
                cache.Bindings.Clear();
            }
            return cache;
        }

        internal static Type? ClrTypeOf(NeoClient client, TypeBinding binding)
        {
            var cache = ClrTypeCache(client);
            if (!cache.Values.TryGetValue(binding, out var result))
                cache.Values[binding] = result = ResolveClrType(client, binding);
            return result;
        }

        private static Type? ResolveClrType(NeoClient client, TypeBinding binding)
        {
            switch (binding.Kind)
            {
                case TypeBindingKind.Definition:
                    return ClrDefinitionOf(client, binding.Definition!);
                case TypeBindingKind.Open:
                    {
                        if (ClrDefinitionOf(client, binding.Definition!) is not Type owner)
                            return null;
                        int position = DeclaredParameters(client, binding.Definition!) is { } parameters
                            ? parameters.FindIndex(parameter => parameter.id == binding.Param)
                            : int.Parse(binding.Param!, CultureInfo.InvariantCulture);
                        Type[] open = owner.GetGenericArguments();
                        return position >= 0 && position < open.Length ? open[position] : null;
                    }
                case TypeBindingKind.MethodParam:
                    return null;
            }
            TypeHead head = binding.Head!;
            if (head.IsOpaque)
                return null;
            if (!head.Required && TypeBindings.IsValueType(head))
                return ClrTypeOf(client, binding.WithRequired(true)) is Type value ? typeof(Nullable<>).MakeGenericType(value) : null;
            switch (head.Type)
            {
                case MemberKind.Object:
                    foreach ((Type clr, NeoObjectTypeKind? objectType) in objectTypes)
                    {
                        if (objectType == head.ObjectType)
                            return clr;
                    }
                    return null;
                case MemberKind.Enum:
                    return client.TypeArguments.TryGetEnumType(head.EnumId!, out Type option) ? option : null;
                case MemberKind.Class:
                    switch (NeoSystemComparerClasses.NameOf(head.ClassId!))
                    {
                        case NeoSystemComparerClasses.ReferenceEqualityComparer:
                            return typeof(NeoReferenceEqualityComparer);
                        case NeoSystemComparerClasses.EqualityComparer:
                            return Construct(client, typeof(EqualityComparer<>), binding, null);
                        case NeoSystemComparerClasses.Comparer:
                            return Construct(client, typeof(Comparer<>), binding, null);
                    }
                    if (!client.TypeArguments.TryGetClassType(head.ClassId!, out Type schemaClass))
                        return null;
                    if (!schemaClass.IsGenericTypeDefinition)
                        return binding.Bindings is null ? schemaClass : null;
                    var parameters = ClassParameters(client, head.ClassId!);
                    if (binding.BindingMap is { } arguments)
                    {
                        TypeBinding key = binding;
                        TypeBinding? second = null;
                        if (parameters is { Count: 1 or 2 })
                        {
                            if (!arguments.TryGetValue(parameters[0].id, out var argument))
                                return null;
                            key = argument;
                            if (parameters.Count == 2)
                            {
                                if (!arguments.TryGetValue(parameters[1].id, out var other))
                                    return null;
                                second = Erased(other);
                            }
                        }
                        if (constructions.TryGetValue((schemaClass, Erased(key), second), out var registered))
                            return registered.Type;
                    }
                    return Construct(client, schemaClass, binding, parameters, WritableArgument);
                case MemberKind.Interface:
                    return client.TypeArguments.TryGetInterfaceType(head.InterfaceId!, out Type contract)
                        ? Construct(client, contract, binding, client.TryGetInterface(head.InterfaceId!, out Interface? record) ? record.genericParams : null)
                        : null;
            }
            if (head.Type == MemberKind.Tuple)
            {
                int count = binding.Bindings?.Count ?? 0;
                if (count < 1)
                    return null;
                var elements = new Type[count];
                for (int index = 0; index < count; index++)
                {
                    if (ClrTypeOf(client, binding.At(index)) is not Type element)
                        return null;
                    elements[index] = element;
                }
                return ConstructClrTuple(elements);
            }
            if (head.Type is MemberKind.List or MemberKind.Set or MemberKind.Dictionary or MemberKind.NSDelegate or MemberKind.Reference)
            {
                Type? definition = ClrDefinitionOf(client, new TypeDefinition(head.Type, arity: binding.Bindings?.Count));
                return definition is null ? null : Construct(client, definition, binding, null);
            }
            foreach ((Type clr, MemberKind kind) in leafTypes)
            {
                if (kind == head.Type)
                    return clr;
            }
            return null;
        }

        private static List<GenericParamDeclaration>? ClassParameters(NeoClient client, string classId) =>
            client.TryGetClass(classId, out NeoSchemaClass? schemaClass) ? schemaClass.genericParams : null;

        /// <summary><paramref name="definition"/> closed over <paramref name="binding"/>'s arguments, in declared or positional order.</summary>
        private static Type? Construct(NeoClient client, Type definition, TypeBinding binding, List<GenericParamDeclaration>? parameters,
            Func<NeoClient, TypeBinding, Type?>? argumentType = null)
        {
            if (!definition.IsGenericTypeDefinition)
                return binding.Bindings is null ? definition : null;
            if (binding.Bindings is not { } bindings)
                return null;
            var arguments = new Type[bindings.Count];
            for (int index = 0; index < arguments.Length; index++)
            {
                string key = parameters is { } declared ? declared[index].id : index.ToString(CultureInfo.InvariantCulture);
                if (!bindings.TryGetValue(key, out TypeBinding? argument) || (argumentType is null ? ClrTypeOf(client, argument) : argumentType(client, argument)) is not Type clr)
                    return null;
                arguments[index] = clr;
            }
            return definition.GetGenericArguments().Length == arguments.Length ? definition.MakeGenericType(arguments) : null;
        }

        private static Type? ClrDefinitionOf(NeoClient client, TypeDefinition definition)
        {
            if (definition.Nullable)
                return typeof(Nullable<>);
            int arity = definition.Arity ?? 0;
            switch (definition.Type)
            {
                case MemberKind.List:
                    return typeof(List<>);
                case MemberKind.Set:
                    return typeof(HashSet<>);
                case MemberKind.Dictionary:
                    return typeof(Dictionary<,>);
                case MemberKind.Reference:
                    return typeof(NeoReference<>);
                case MemberKind.Tuple:
                    return arity >= 1 && arity <= valueTupleDefinitions.Length ? valueTupleDefinitions[arity - 1] : null;
                case MemberKind.NSDelegate:
                    return arity >= 1 && arity <= delegateDefinitions.Length ? delegateDefinitions[arity - 1] : null;
                case MemberKind.Class:
                    return client.TypeArguments.TryGetClassType(definition.ClassId!, out Type schemaClass) ? schemaClass : null;
                case MemberKind.Interface:
                    return client.TypeArguments.TryGetInterfaceType(definition.InterfaceId!, out Type contract) ? contract : null;
                default:
                    return null;
            }
        }
    }
}
