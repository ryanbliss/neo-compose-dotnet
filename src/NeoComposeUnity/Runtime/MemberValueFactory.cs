// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace NeoCompose.Runtime
{
    /// <summary>
    /// Builds the right concrete <see cref="MemberValue"/> subclass
    /// for a given member and a (typeless) payload. Used by Saved
    /// variants when materializing a fresh value row — it converts the
    /// untyped <c>TPayload</c> into a strongly-typed
    /// <c>*MemberValue</c> matching the parent member's kind, or
    /// throws a focused error when the payload doesn't match the
    /// expected shape.
    ///
    /// <para>Centralising this dispatch means new member kinds need
    /// to be added in just one switch (mirroring
    /// <see cref="NeoMember.Create"/>) rather than every Saved
    /// variant's <c>Set</c> method having to know how to class-check
    /// every other kind.</para>
    /// </summary>
    internal static class MemberValueFactory
    {
        // Compare using the same conversion rules as Create, before allocating a
        // replacement row. Only explicit stored overrides may take this path.
        internal static bool MatchesLeaf(Member member, object? payload, MemberValue stored)
        {
            string? classId = null;
            if (payload is NeoValuePayload wrapped)
            {
                if (wrapped.valueRows is { Count: > 0 })
                    return false;
                payload = wrapped.value;
                classId = wrapped.classId;
            }
            if (stored.IsRemoved || stored.classId != classId)
                return false;
            switch (member, stored)
            {
                case (BoolMember, BoolMemberValue row):
                    return row.value == Cast<bool?>(payload, member);
                case (IntMember or FloatMember, NumberMemberValue row):
                    return Same(row.value, NumberPayload(payload, member));
                case (StringMember, StringMemberValue row):
                    return row.neoLocalizationMode == NeoStringLocalizationMode.Literal
                        && row.value == Cast<string?>(payload, member);
                case (DecimalMember, StringMemberValue row):
                    return row.neoLocalizationMode == null && row.value == DecimalPayload(payload, member);
                case (EnumMember or LookupMember or DialogueLookupMember, ArrayMemberValue row):
                    var array = Cast<string[]?>(payload, member);
                    return row.value is null ? array is null
                        : array is not null && System.Linq.Enumerable.SequenceEqual(row.value, array);
                case (SpriteMember, SpriteMemberValue row):
                    var sprite = Cast<SpriteValue?>(payload, member);
                    return row.value is null ? sprite is null : sprite is not null
                        && row.value.fileId == sprite.fileId && row.value.sliceIndex == sprite.sliceIndex;
                case (AudioMember, FileMemberValue row):
                    var file = Cast<FileValue?>(payload, member);
                    return row.value is null ? file is null : file is not null && row.value.fileId == file.fileId;
                case (Vector2Member or Vector2IntMember, Vector2MemberValue row):
                    var v2 = member is Vector2IntMember ? Vector2IntPayload(payload, member) : Vector2Payload(payload, member);
                    return row.value is null ? v2 is null : v2 is not null && Same(row.value.x, v2.x) && Same(row.value.y, v2.y);
                case (Vector3Member or Vector3IntMember, Vector3MemberValue row):
                    var v3 = member is Vector3IntMember ? Vector3IntPayload(payload, member) : Vector3Payload(payload, member);
                    return row.value is null ? v3 is null : v3 is not null
                        && Same(row.value.x, v3.x) && Same(row.value.y, v3.y) && Same(row.value.z, v3.z);
                case (ColorMember, ColorMemberValue row):
                    var color = ColorPayload(payload, member);
                    return row.value is null ? color is null : color is not null
                        && Same(row.value.r, color.r) && Same(row.value.g, color.g)
                        && Same(row.value.b, color.b) && Same(row.value.a, color.a);
                case (ClassMember, ObjectMemberValue row):
                    return row.value is null && payload is null;
                default:
                    return false;
            }
        }

        /// <summary>
        /// <c>default(T)</c>'s payload for a value kind whose default needs no
        /// schema: false, zero, or a zero vector or color. Null for any other
        /// kind; an enum's default is its first option and a tuple's is a row
        /// per element, which the caller builds.
        /// </summary>
        internal static object? DefaultPayload(Member member) => member switch
        {
            BoolMember => false,
            IntMember or FloatMember => 0d,
            DecimalMember => "0",
            Vector2Member or Vector2IntMember => new NeoVector2Value { x = 0d, y = 0d },
            Vector3Member or Vector3IntMember => new NeoVector3Value { x = 0d, y = 0d, z = 0d },
            ColorMember => new NeoColorValue { r = 0f, g = 0f, b = 0f, a = 0f },
            _ => null,
        };

        /// <summary>
        /// Stored-number equality: a float's -0 is a value of its own (P127
        /// §12.1), so it doesn't match +0, and NaN matches NaN.
        /// </summary>
        private static bool Same(double? stored, double? written) =>
            stored is double a && written is double b
                ? a.Equals(b) && double.IsNegative(a) == double.IsNegative(b)
                : stored is null && written is null;

        public static MemberValue Create<TPayload>(
            Member member,
            TPayload? payload,
            string id,
            NeoTimestamp createdAt,
            NeoTimestamp updatedAt)
        {
            object? rawPayload = payload;
            string? classId = null;
            if (rawPayload is NeoValuePayload wrapped)
            {
                rawPayload = wrapped.value;
                classId = wrapped.classId;
            }
            if (member is ClassMember && payload is NeoValuePayload { valueType: not null })
                member = new ObjectMember { id = member.id, name = member.name, kind = MemberKind.Object };
            if (member is ObjectMember objectSlot)
            {
                var boxRow = CreateObjectSlotRow(objectSlot, payload as NeoValuePayload, rawPayload, id, createdAt, updatedAt);
                boxRow.comparer = (payload as NeoValuePayload)?.comparer;
                return boxRow;
            }

            MemberValue created = member switch
            {
                NullMember => new NullMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                },
                BoolMember => new BoolMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = Cast<bool?>(rawPayload, member),
                },
                IntMember or FloatMember => new NumberMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = NumberPayload(rawPayload, member),
                },
                StringMember => new StringMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = Cast<string?>(rawPayload, member),
                    neoLocalizationMode = NeoStringLocalizationMode.Literal,
                },
                DictionaryMember or ClassMember or FunctionRefMember => new ObjectMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = Cast<Dictionary<string, string>?>(rawPayload, member),
                },
                DelegateMember => new DelegateMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = Cast<NeoDelegateValue?>(rawPayload, member),
                },
                ActionMember => new ActionMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    // An action's rest state is the empty set, never null, so
                    // an absent payload materializes as an empty listener list
                    // rather than an unbound value.
                    value = Cast<NeoActionValue?>(rawPayload, member)
                        ?? new NeoActionValue(),
                },
                TupleMember or ListMember or EnumMember or LookupMember or DialogueLookupMember => new ArrayMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = Cast<string[]?>(rawPayload, member),
                },
                SpriteMember => new SpriteMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = Cast<SpriteValue?>(rawPayload, member),
                },
                AudioMember => new FileMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = Cast<FileValue?>(rawPayload, member),
                },
                Vector2Member => new Vector2MemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = Vector2Payload(rawPayload, member),
                },
                Vector2IntMember => new Vector2MemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = Vector2IntPayload(rawPayload, member),
                },
                Vector3Member => new Vector3MemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = Vector3Payload(rawPayload, member),
                },
                Vector3IntMember => new Vector3MemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = Vector3IntPayload(rawPayload, member),
                },
                ColorMember => new ColorMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = ColorPayload(rawPayload, member),
                },
                DecimalMember => new StringMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = DecimalPayload(rawPayload, member),
                },
                // P67 §7.4 — the stored value is the atomic
                // {classId, variantId} pair; null is "no selection".
                // P67 §7.4 — the stored value is the atomic
                // {classId, variantId} pair; null is "no selection".
                VariantMember => new VariantMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = Cast<VariantRefValue?>(rawPayload, member),
                },
                NSPropertyMember => new NullMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                },
                GenericMember generic => throw new System.InvalidOperationException(
                    $"Cannot create a value row for Generic member '{generic.id}' ({generic.name}, param '{generic.genericParamId}') — Generic slots must be substituted to their binding member before value creation (is the enclosing collection row missing its genericBindings stamp?)."),
                _ => throw new System.ArgumentException(
                    $"Unknown member type {member.GetType().Name}",
                    nameof(member)),
            };
            created.classId = classId;
            created.comparer = (payload as NeoValuePayload)?.comparer;
            return created;
        }

        /// <summary>
        /// An object field's row (P127 §1.3): a box stores its payload as a
        /// field of its held type, <c>new object()</c> stores <c>{}</c>, and
        /// null stores a null row. A class value arrives as a reference.
        /// </summary>
        private static MemberValue CreateObjectSlotRow(
            ObjectMember slot,
            NeoValuePayload? wrapped,
            object? rawPayload,
            string id,
            NeoTimestamp createdAt,
            NeoTimestamp updatedAt)
        {
            if (wrapped?.valueType is TypeBinding valueType)
            {
                MemberValue box;
                if (wrapped.heldMember is Member held)
                {
                    box = Create(held, rawPayload, id, createdAt, updatedAt);
                }
                else if (rawPayload is JObject comparer)
                {
                    box = new PayloadMemberValue
                    {
                        id = id,
                        createdAt = createdAt,
                        updatedAt = updatedAt,
                        value = comparer,
                    };
                }
                else
                {
                    box = new ObjectMemberValue
                    {
                        id = id,
                        createdAt = createdAt,
                        updatedAt = updatedAt,
                        value = new Dictionary<string, string>(),
                    };
                }
                box.valueType = valueType;
                if (wrapped.origin is { } origin)
                    NeoGeneratedTypesSupport.RememberBox(box, origin);
                return box;
            }
            // A Type, CultureInfo or NumberFormatInfo slot stores its payload directly (P127 §1.3).
            if (rawPayload is JObject payload && slot.objectType is NeoObjectTypeKind.Type or NeoObjectTypeKind.CultureInfo or NeoObjectTypeKind.NumberFormatInfo)
            {
                var declared = new PayloadMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = payload,
                };
                if (wrapped?.origin is { } written)
                    NeoGeneratedTypesSupport.RememberBox(declared, written);
                return declared;
            }
            if (rawPayload is null)
            {
                return new NullMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                };
            }
            throw new System.ArgumentException(
                $"Object field '{slot.name}' takes a payload from {nameof(NeoGeneratedTypesSupport)}.{nameof(NeoGeneratedTypesSupport.ObjectValue)}, not {rawPayload.GetType().Name}.",
                nameof(rawPayload));
        }

        /// <summary>
        /// P43 §1 — the member's <b>computed</b> default, or null when its
        /// default is literal or absent. Dispatches per kind because the typed
        /// <c>defaultValue</c> carrier lives on the member subclass, not on the
        /// base.
        /// </summary>
        internal static InitializerBody? InitializerOf(Member schemaMember) => DefaultOf(schemaMember)?.init;

        /// <summary>
        /// An optional Class member whose literal default is null. It is the
        /// one declared default a construction stores no row for, so a sparse
        /// row omits it and readers resolve it to null.
        /// </summary>
        internal static bool IsLiteralNullClassDefault(Member schemaMember) =>
            schemaMember is ClassMember { Requirement: NeoMemberRequirementKind.Optional, defaultValue: { value: null, init: null } };

        internal static MemberValueBase? DefaultOf(Member schemaMember)
        {
            return schemaMember switch
            {
                NullMember member => member.defaultValue,
                BoolMember member => member.defaultValue,
                IntMember member => member.defaultValue,
                FloatMember member => member.defaultValue,
                StringMember member => member.defaultValue,
                DictionaryMember member => member.defaultValue,
                ListMember member => member.defaultValue,
                TupleMember member => member.defaultValue,
                ClassMember member => member.defaultValue,
                GenericMember member => member.defaultValue,
                ObjectMember member => member.defaultValue,
                EnumMember member => member.defaultValue,
                LookupMember member => member.defaultValue,
                DialogueLookupMember member => member.defaultValue,
                SpriteMember member => member.defaultValue,
                AudioMember member => member.defaultValue,
                Vector2Member member => member.defaultValue,
                Vector2IntMember member => member.defaultValue,
                Vector3Member member => member.defaultValue,
                Vector3IntMember member => member.defaultValue,
                ColorMember member => member.defaultValue,
                DecimalMember member => member.defaultValue,
                DelegateMember member => member.defaultValue,
                ActionMember member => member.defaultValue,
                VariantMember member => member.defaultValue,
                _ => null,
            };
        }

        internal static MemberValueBase ConvertDeclarationDefault(
            MemberValueBase source, System.Type carrierType)
        {
            if (source.init is null)
                return (MemberValueBase)JObject.FromObject(source).ToObject(carrierType, NeoInterningJsonReader.ProjectSerializer)!;
            System.Type concreteType = TypedHierarchyMap.ResolveByContext(carrierType, typeof(MemberValueBase<>))
                ?? throw new System.InvalidOperationException($"No default carrier exists for '{carrierType}'.");
            var result = (MemberValueBase)System.Activator.CreateInstance(concreteType);
            result.init = source.init;
            result.changeListeners = source.changeListeners?.Copy();
            result.changeListenerEndpoints = source.changeListenerEndpoints?.Copy();
            return result;
        }

        public static MemberValue? CreateFromDefault(
            Member schemaMember,
            string id,
            NeoTimestamp createdAt,
            NeoTimestamp updatedAt)
        {
            // P43 §1.1 — an init-backed default carries no `value` and no
            // `classId` by construction (the union guard rejects a container
            // holding both), so reading it as a literal here would hand the
            // caller a silently empty row: a read-only member declared
            // `Foo X = new Bar();` would read back as null. Only the
            // construction path can evaluate an initializer, so this path fails
            // closed with the same message
            // NeoGeneratedTypesSupport.CreateDefaultValueRow raises rather than
            // guessing a value. Evaluating here is not an option: this factory
            // is handed a member and nothing else — no client, no evaluator
            // context, and no `createdValues` list to own the rows an
            // initializer produces.
            if (InitializerOf(schemaMember) is not null)
            {
                throw new System.InvalidOperationException(
                    $"Member '{schemaMember.name}' ({schemaMember.id}) has a computed default and cannot be materialized as a literal.");
            }
            return schemaMember switch
            {
                NullMember member => member.defaultValue is null ? null : new NullMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = member.defaultValue.value,
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                BoolMember member => member.defaultValue is null ? null : new BoolMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = member.defaultValue.value,
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                IntMember member => member.defaultValue is null ? null : new NumberMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = member.defaultValue.value,
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                FloatMember member => member.defaultValue is null ? null : new NumberMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = member.defaultValue.value,
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                StringMember member => member.defaultValue is null ? null : new StringMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = member.defaultValue.value,
                    neoLocalizationMode = (member.defaultValue as StringMemberValueBase)?.neoLocalizationMode,
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                DictionaryMember member => member.defaultValue is null ? null : new ObjectMemberValue
                {
                    comparer = NeoClient.CopyCollectionComparer(member.defaultValue.comparer),
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = CloneDictionary(member.defaultValue.value),
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                ClassMember member => member.defaultValue is null ? null : new ObjectMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = CloneDictionary(member.defaultValue.value),
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                TupleMember member => member.defaultValue is null ? null : new ArrayMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = CloneArray(member.defaultValue.value),
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                ListMember member => member.defaultValue is null ? null : new ArrayMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = CloneArray(member.defaultValue.value),
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                EnumMember member => member.defaultValue is null ? null : new ArrayMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = CloneArray(member.defaultValue.value),
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                LookupMember member => member.defaultValue is null ? null : new ArrayMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = CloneArray(member.defaultValue.value),
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                DialogueLookupMember member => member.defaultValue is null ? null : new ArrayMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = CloneArray(member.defaultValue.value),
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                NSPropertyMember member => member.defaultValue is null ? null : new NullMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = member.defaultValue.value,
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                FunctionMember member => member.defaultValue is null ? null : new NullMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = member.defaultValue.value,
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                NSFunctionMember member => member.defaultValue is null ? null : new NullMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = member.defaultValue.value,
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                FunctionRefMember member => member.defaultValue is null ? null : new ObjectMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = CloneDictionary(member.defaultValue.value),
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                SpriteMember member => member.defaultValue is null ? null : new SpriteMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = CloneSpriteValue(member.defaultValue.value),
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                AudioMember member => member.defaultValue is null ? null : new FileMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = CloneFileValue(member.defaultValue.value),
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                Vector2Member member => member.defaultValue is null ? null : new Vector2MemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = CloneVector2Value(member.defaultValue.value),
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                Vector2IntMember member => member.defaultValue is null ? null : new Vector2MemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = CloneVector2Value(member.defaultValue.value),
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                Vector3Member member => member.defaultValue is null ? null : new Vector3MemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = CloneVector3Value(member.defaultValue.value),
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                Vector3IntMember member => member.defaultValue is null ? null : new Vector3MemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = CloneVector3Value(member.defaultValue.value),
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                ColorMember member => member.defaultValue is null ? null : new ColorMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = CloneColorValue(member.defaultValue.value),
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                DecimalMember member => member.defaultValue is null ? null : new StringMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = member.defaultValue.value,
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                DelegateMember member => member.defaultValue is null ? null : new DelegateMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = member.defaultValue.value,
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                // The listener set is mutable and every subscription writes
                // it back, so the declaration default is deep-copied: handing
                // the schema object over by reference would let a runtime
                // `+=` on one row edit the default every other row reads.
                ActionMember member => member.defaultValue is null ? null : new ActionMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = member.defaultValue.value?.PersistedCopy()
                        ?? new NeoActionValue(),
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                // P67 §6. The pair is selected atomically, and it is COPIED
                // rather than aliased for the same reason the Sprite/Vector/
                // Color arms copy theirs: a row that aliased the shared
                // declaration default would let one instance's write edit the
                // default every other instance reads.
                // P67 §6. The pair is selected atomically, and it is COPIED
                // rather than aliased for the same reason the Sprite/Vector/
                // Color arms copy theirs: a row that aliased the shared
                // declaration default would let one instance's write edit the
                // default every other instance reads.
                VariantMember member => member.defaultValue is null ? null : new VariantMemberValue
                {
                    id = id,
                    createdAt = createdAt,
                    updatedAt = updatedAt,
                    value = member.defaultValue.value is null
                        ? null
                        : new VariantRefValue
                        {
                            classId = member.defaultValue.value.classId,
                            variantId = member.defaultValue.value.variantId,
                            rowValueId = member.defaultValue.value.rowValueId,
                        },
                    classId = member.defaultValue.classId,
                    changeListeners = member.defaultValue.changeListeners?.Copy(),
                    changeListenerEndpoints = member.defaultValue.changeListenerEndpoints?.Copy(),
                },
                // A Type, CultureInfo or NumberFormatInfo slot's default is its payload (P127 §1.3).
                ObjectMember { objectType: NeoObjectTypeKind.Type or NeoObjectTypeKind.CultureInfo or NeoObjectTypeKind.NumberFormatInfo } member
                    => member.defaultValue?.value is JObject payload
                        ? new PayloadMemberValue
                        {
                            id = id,
                            createdAt = createdAt,
                            updatedAt = updatedAt,
                            value = (JObject)payload.DeepClone(),
                        }
                        : null,
                _ => null,
            };
        }

        // Cast<double?> would box the converted number on every write.
        // NeoScript numbers are doubles, so that test comes first. An int
        // has no -0 (P127 §12.1): only a Float slot keeps its sign.
        private static double? NumberPayload(object? payload, Member member) => payload switch
        {
            double d => member is IntMember ? d + 0d : d,
            null => null,
            int i => i,
            float f => f,
            _ => throw NumberPayloadMismatch(payload, member),
        };

        // Its own method so the message's string building stays off
        // NumberPayload's frame.
        private static System.ArgumentException NumberPayloadMismatch(object payload, Member member) =>
            new System.ArgumentException(
                $"Cannot set {member.GetType().Name} {member.id} from " +
                $"{payload.GetType().Name}; expected {nameof(System.Double)}",
                nameof(payload));

        private static TExpected Cast<TExpected>(object? payload, Member member)
        {
            // Allow null when TExpected admits it (Nullable<T> for value
            // classes, or any reference type).
            if (payload is null)
                return default!;
            if (payload is TExpected match)
                return match;
            if (typeof(TExpected) == typeof(SpriteValue)
                && ToSpriteValue(payload) is SpriteValue sprite)
                return (TExpected)(object)sprite;
            if (typeof(TExpected) == typeof(FileValue)
                && ToFileValue(payload) is FileValue file)
                return (TExpected)(object)file;
            // Evaluated NeoScript values box string arrays (enum selections,
            // lookup ref lists) as object[]; unbox when every element fits.
            if (typeof(TExpected) == typeof(string[])
                && payload is object?[] boxed
                && System.Array.TrueForAll(boxed, element => element is string))
            {
                var strings = new string[boxed.Length];
                for (var index = 0; index < boxed.Length; index++)
                {
                    strings[index] = (string)boxed[index]!;
                }
                return (TExpected)(object)strings;
            }
            // A multi-select Enum or a dialogue set stores its option or
            // dialogue ids; script holds it as a set of them (P105).
            if (typeof(TExpected) == typeof(string[])
                && payload is NeoScript.RuntimeSet set
                && member is EnumMember { Selection: NeoMemberSelectionKind.Multi }
                    or DialogueLookupMember { Selection: NeoMemberSelectionKind.Multi })
                return (TExpected)(object)SelectionIds(set, member);
            throw new System.ArgumentException(
                $"Cannot set {member.GetType().Name} {member.id} from " +
                $"{payload.GetType().Name}; expected {typeof(TExpected).Name}",
                nameof(payload));
        }

        private static string[] SelectionIds(NeoScript.RuntimeSet set, Member member)
        {
            var ids = new string[set.Count];
            int index = 0;
            foreach (object? entry in set)
            {
                ids[index++] = NeoScriptValueMarshaller.EnumOptionId(entry is object?[] { Length: 1 } selected ? selected[0] : entry)
                    ?? throw new System.ArgumentException(
                        $"Cannot set {member.GetType().Name} {member.id} from a set holding {entry?.GetType().Name ?? "null"}; expected option or dialogue ids",
                        nameof(set));
            }
            return ids;
        }

        internal static SpriteValue? ToSpriteValue(object? value)
        {
            if (value is null)
                return null;
            if (value is SpriteValue spriteValue)
                return spriteValue;
            if (value is JObject obj)
            {
                var fileId = obj["fileId"]?.Value<string>();
                var sliceIndex = obj["sliceIndex"]?.Value<int?>();
                return fileId == null
                    ? null
                    : new SpriteValue { fileId = fileId!, StoredSliceIndex = sliceIndex };
            }
            if (value is IDictionary<string, object?> dict &&
                dict.TryGetValue("fileId", out var rawFileId) &&
                rawFileId is string dictFileId)
            {
                if (!dict.TryGetValue("sliceIndex", out var rawSliceIndex) || rawSliceIndex is null)
                    return new SpriteValue { fileId = dictFileId };
                return rawSliceIndex switch
                {
                    int i => new SpriteValue { fileId = dictFileId, sliceIndex = i },
                    long l => new SpriteValue { fileId = dictFileId, sliceIndex = (int)l },
                    double d => new SpriteValue { fileId = dictFileId, sliceIndex = System.Convert.ToInt32(d) },
                    _ => null,
                };
            }
            return null;
        }

        internal static FileValue? ToFileValue(object? value)
        {
            if (value is null)
                return null;
            if (value is FileValue fileValue)
                return fileValue;
            if (value is JObject obj)
            {
                var fileId = obj["fileId"]?.Value<string>();
                return string.IsNullOrWhiteSpace(fileId)
                    ? null
                    : new FileValue { fileId = fileId! };
            }
            if (value is IDictionary<string, object?> dict &&
                dict.TryGetValue("fileId", out var rawFileId) &&
                rawFileId is string dictFileId)
            {
                return new FileValue { fileId = dictFileId };
            }
            return null;
        }

        private static string[]? CloneArray(string[]? source)
        {
            if (source is null)
                return null;
            var clone = new string[source.Length];
            System.Array.Copy(source, clone, source.Length);
            return clone;
        }

        private static Dictionary<string, string>? CloneDictionary(
            Dictionary<string, string>? source)
        {
            return source is null
                ? null
                : new Dictionary<string, string>(source);
        }

        private static FileValue? CloneFileValue(FileValue? source)
        {
            return source is null
                ? null
                : new FileValue { fileId = source.fileId };
        }

        private static SpriteValue? CloneSpriteValue(SpriteValue? source)
        {
            return source is null
                ? null
                : source.Copy();
        }

        private static NeoVector2Value? CloneVector2Value(NeoVector2Value? source)
        {
            return source is null
                ? null
                : new NeoVector2Value { x = source.x, y = source.y };
        }

        private static NeoVector3Value? CloneVector3Value(NeoVector3Value? source)
        {
            return source is null
                ? null
                : new NeoVector3Value { x = source.x, y = source.y, z = source.z };
        }

        private static NeoColorValue? CloneColorValue(NeoColorValue? source)
        {
            return source is null
                ? null
                : new NeoColorValue
                {
                    r = source.r,
                    g = source.g,
                    b = source.b,
                    a = source.a,
                };
        }

        private static string? DecimalPayload(object? payload, Member member)
        {
            if (payload is null)
                return null;
            if (payload is string canonical)
                return canonical;
            if (payload is decimal value)
                return NeoDecimalValues.Format(value);
            throw PayloadError(payload, member, "Decimal");
        }

        private static NeoColorValue? ColorPayload(object? payload, Member member)
        {
            if (payload is null)
                return null;
            if (payload is NeoColorValue raw)
                return raw;
            if (payload is Color color)
                return NeoColorValues.FromColor(color);
            if (payload is NeoReadOnlyColor wrapper)
                return NeoColorValues.FromColor(wrapper.Value);
            throw PayloadError(payload, member, "Color");
        }

        private static NeoVector2Value? Vector2Payload(object? payload, Member member)
        {
            if (payload is null)
                return null;
            if (payload is NeoVector2Value raw)
                return new NeoVector2Value { x = (float)raw.x, y = (float)raw.y };
            if (payload is Vector2 vector)
                return NeoVectorValues.FromVector2(vector);
            if (payload is NeoReadOnlyVector2 wrapper)
                return NeoVectorValues.FromVector2(wrapper.Value);
            throw PayloadError(payload, member, "Vector2");
        }

        private static NeoVector2Value? Vector2IntPayload(object? payload, Member member)
        {
            if (payload is null)
                return null;
            if (payload is NeoVector2Value raw)
            {
                if (!NeoNumbers.IsWhole(raw.x) || !NeoNumbers.IsWhole(raw.y))
                    throw PayloadError(payload, member, "Vector2Int");
                // An int component has no -0 (P127 §12.1).
                return raw.x == 0 || raw.y == 0 ? new NeoVector2Value { x = raw.x + 0d, y = raw.y + 0d } : raw;
            }
            if (payload is Vector2Int vector)
                return NeoVectorValues.FromVector2Int(vector);
            if (payload is NeoReadOnlyVector2Int wrapper)
                return NeoVectorValues.FromVector2Int(wrapper.Value);
            throw PayloadError(payload, member, "Vector2Int");
        }

        private static NeoVector3Value? Vector3Payload(object? payload, Member member)
        {
            if (payload is null)
                return null;
            if (payload is NeoVector3Value raw)
                return new NeoVector3Value { x = (float)raw.x, y = (float)raw.y, z = (float)raw.z };
            if (payload is Vector3 vector)
                return NeoVectorValues.FromVector3(vector);
            if (payload is NeoReadOnlyVector3 wrapper)
                return NeoVectorValues.FromVector3(wrapper.Value);
            throw PayloadError(payload, member, "Vector3");
        }

        private static NeoVector3Value? Vector3IntPayload(object? payload, Member member)
        {
            if (payload is null)
                return null;
            if (payload is NeoVector3Value raw)
            {
                if (!NeoNumbers.IsWhole(raw.x) || !NeoNumbers.IsWhole(raw.y) || !NeoNumbers.IsWhole(raw.z))
                    throw PayloadError(payload, member, "Vector3Int");
                return raw.x == 0 || raw.y == 0 || raw.z == 0
                    ? new NeoVector3Value { x = raw.x + 0d, y = raw.y + 0d, z = raw.z + 0d }
                    : raw;
            }
            if (payload is Vector3Int vector)
                return NeoVectorValues.FromVector3Int(vector);
            if (payload is NeoReadOnlyVector3Int wrapper)
                return NeoVectorValues.FromVector3Int(wrapper.Value);
            throw PayloadError(payload, member, "Vector3Int");
        }

        private static System.ArgumentException PayloadError(
            object payload,
            Member member,
            string expected)
        {
            return new System.ArgumentException(
                $"Cannot set {member.GetType().Name} {member.id} from " +
                $"{payload.GetType().Name}; expected {expected}",
                nameof(payload));
        }
    }
}
