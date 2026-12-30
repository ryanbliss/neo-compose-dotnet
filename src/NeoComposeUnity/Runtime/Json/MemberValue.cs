// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NeoCompose.Runtime.Json
{
    // =========================================================================
    // Two parallel polymorphic hierarchies bridged by a generic interface.
    //
    //   * MemberValueBase / MemberValueBase<TValue> — mirrors TS-side
    //     IMemberValueBase. Used ONLY as the carrier for
    //     Member.defaultValue. No id / timestamps / projectId — those
    //     belong to stored rows, not embedded carriers.
    //
    //   * MemberValue / MemberValue<TValue> — mirrors TS-side
    //     IMemberValue (= IMemberValueProps + IWithMongoId). Used for
    //     entries in the `values` map. Carries id / timestamps / projectId,
    //     all REQUIRED (the export only ships fully-stored rows).
    //
    //   * IMemberValueBase<TValue> — generic interface implemented by
    //     both the embedded-carrier and stored-row forms for the same
    //     payload type. Lets consumer code work generically against either
    //     form: `void SetValue<T>(IMemberValueBase<T> v, T x)`.
    //
    // Layered structure:
    //
    //   IMemberValueBase                  ← non-generic (just classId)
    //   IMemberValueBase<TValue>          ← adds typed value
    //
    //   MemberValueBase : IMemberValueBase                      (classId only)
    //   MemberValueBase<TValue> : MemberValueBase, IMemberValueBase<TValue>
    //
    //   MemberValue : MemberValueBase                           (+ id/timestamps)
    //   MemberValue<TValue> : MemberValue, IMemberValueBase<TValue>
    //
    //   <Shape>MemberValueBase : MemberValueBase<concrete-type>  (× 6)
    //   <Shape>MemberValue     : MemberValue<concrete-type>      (× 6)
    //
    // Both hierarchies are dispatched by the JSON shape of the `value` field.
    // The TS wire has no `type` discriminator on values; the type is implied
    // by the parent member. Six subclasses on each side cover the
    // possible JSON shapes (Null / Bool / Number / String / Array / Object).
    // For member kinds that share a JSON shape (Int+Float → number;
    // List+Enum+Lookup → array; Class+Dictionary → object), callers
    // disambiguate via the parent Member's `kind`.
    //
    // Per-subclass `value` is nullable: the parent member may have
    // `required: false`, in which case the stored payload can legitimately
    // be null. Nullability is encoded into the type argument itself —
    // concretes pass `bool?` / `double?` / `string?` / `string[]?` /
    // `Dictionary<string,string>?` — rather than a `TValue?` syntax that
    // requires a struct/class constraint to resolve correctly. The
    // generic just stores `TValue` directly. Reading site:
    //   ((NumberMemberValueBase)x).value      // double?
    //   ((StringMemberValueBase)x).value      // string?
    //
    // Fields are auto-properties (not public fields) because C# interface
    // members must be properties. Newtonsoft serializes properties identically
    // to fields — wire shape unchanged.
    // =========================================================================

    // -------------------------------------------------------------------------
    // Interfaces.
    // -------------------------------------------------------------------------

    /// <summary>
    /// Common surface across every <see cref="MemberValueBase"/> and
    /// <see cref="MemberValue"/> subclass — the shared <c>classId</c>
    /// override (mirrors TS-side <c>classId?: string | null</c>). Consumers
    /// that need typed access to the polymorphic <c>value</c> field
    /// should use <see cref="IMemberValueBase{TValue}"/> instead.
    /// </summary>
    public interface IMemberValueBase
    {
        string? classId
        {
            get; set;
        }
    }

    /// <summary>
    /// Generic bridge across the embedded-carrier and stored-row forms
    /// for the same payload shape. Implemented by
    /// <see cref="MemberValueBase{TValue}"/> and
    /// <see cref="MemberValue{TValue}"/>, so consumer code can write
    /// one path that works on either form:
    /// <code>
    /// void Bump(IMemberValueBase&lt;double?&gt; v) =&gt; v.value = (v.value ?? 0) + 1;
    /// </code>
    /// <para>The <c>?</c> on the type argument is intentional — pass the
    /// already-nullable form (<c>double?</c>, <c>string?</c>, etc.). The
    /// interface stores <c>TValue</c> directly; nullability lives in the
    /// type argument rather than in a <c>TValue?</c> syntax that would
    /// require a struct/class constraint to resolve.</para>
    /// </summary>
    public interface IMemberValueBase<TValue> : IMemberValueBase
    {
        TValue? value
        {
            get; set;
        }
    }

    // -------------------------------------------------------------------------
    // MemberValueBase — embedded carrier (Member.defaultValue).
    // -------------------------------------------------------------------------

    /// <summary>
    /// Non-generic base for <see cref="MemberValueBase{TValue}"/> —
    /// holds the polymorphism-anchor [JsonConverter] member and the
    /// classId field shared by every shape. Six concrete variants (one per
    /// JSON shape) extend either this directly (Null) or the typed
    /// <see cref="MemberValueBase{TValue}"/> intermediate.
    /// </summary>
    /// <summary>
    /// P43 §1 — a <b>computed</b> default. Mirrors TS-side
    /// <c>INSInitializerBody</c>: the authored NeoScript source plus the
    /// server-compiled IR, following the <c>NSFunction</c>
    /// <c>code</c>+<c>action</c> precedent.
    ///
    /// <para><see cref="compiled"/> is optional on the wire only because a
    /// <b>client write</b> never supplies it (the server compiles). Every
    /// exported initializer carries one, so the SDK treats its absence as a
    /// stale export and says so rather than silently producing no value.</para>
    /// </summary>
    public sealed class InitializerBody
    {
        /// <summary>Authored NeoScript initializer expression source.</summary>
        public string code = null!;

        /// <summary>Server-compiled IR. Never accepted from a client write.</summary>
        public FunctionWithReturnType? compiled;
    }

    [JsonConverter(typeof(MemberValueBaseConverter))]
    public abstract class MemberValueBase : IMemberValueBase
    {
        // Most rows carry only a scalar or a field map. Keep optional schema and
        // listener data together, and isolate the holder when a row is shadowed.
        private protected sealed class Metadata
        {
            internal NeoChangeListenerMap? changeListeners;
            internal NeoChangeListenerEndpoints? changeListenerEndpoints;
            internal InitializerBody? init;
            internal TypeBinding? valueType;
            internal NeoCollectionComparer? comparer;
            internal NeoTypeSource? typeSource;
            internal Dictionary<string, TypeBinding>? genericBindings;
            internal string? instanceVariantId;
            internal string? instanceVariantRowValueId;
            internal string? instanceAppliedVariantRowValueId;
            internal string? appliedVariantId;
            internal IReadOnlyDictionary<string, TypeBinding>? placedBindings;
            internal NeoChangeListenerMap? copiedChangeListeners;


            internal bool shared;

            internal Metadata Copy()
            {
                var copy = (Metadata)MemberwiseClone();
                copy.shared = false;
                return copy;
            }
        }

        private protected Metadata? metadata;

        private protected MemberValueBase CopyRow()
        {
            // A shallow copy shares the placement record. Open its pending
            // child first so both rows receive the same field map.
            if (this is ObjectMemberValue { tileView: { PendingCell: { } client } } tile)
                client.OpenTileCell(tile, tile.tileView);
            var row = (MemberValueBase)MemberwiseClone();
            if (metadata is not null)
                metadata.shared = true;
            return row;
        }

        private protected Metadata WritableMetadata()
        {
            if (metadata is null)
                metadata = new();
            else if (metadata.shared)
                metadata = metadata.Copy();
            return metadata;
        }

        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public NeoChangeListenerMap? changeListeners
        {
            get => metadata?.changeListeners;
            set
            {
                if (value != null || metadata != null)
                    WritableMetadata().changeListeners = value;
            }
        }

        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public NeoChangeListenerEndpoints? changeListenerEndpoints
        {
            get => metadata?.changeListenerEndpoints;
            set
            {
                if (value != null || metadata != null)
                    WritableMetadata().changeListenerEndpoints = value;
            }
        }

        public string? classId
        {
            get; set;
        }

        /// <summary>
        /// P43 §1 / P61 §3 — set iff this container is an
        /// <b>init-backed declaration</b>: the value is produced by evaluating
        /// <see cref="InitializerBody.compiled"/> when an enclosing instance is
        /// constructed rather than read from <c>value</c>.
        /// Mutually exclusive with <c>value</c>/<c>classId</c> — a computed
        /// default stores no baked value and no concrete class (both come from
        /// evaluation), and the converters reject a container carrying both.
        ///
        /// <para>Declared on the non-generic base rather than on
        /// <see cref="MemberValueBase{TValue}"/> so it is equally available on
        /// a stored <see cref="MemberValue"/> row inside a member-default
        /// declaration graph. P61 forbids <c>init</c> on instance rows: those
        /// rows arrive with their materialized <c>value</c>, concrete
        /// <c>classId</c>, and (when needed) <c>constructorArgs</c>.</para>
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public InitializerBody? init
        {
            get => metadata?.init;
            set
            {
                if (value != null || metadata != null)
                    WritableMetadata().init = value;
            }
        }

        /// <summary>
        /// P127 §1.3. The closed type of a non-row value held by an
        /// <c>object</c>, <c>ValueType</c>, <c>Enum</c> or interface slot,
        /// beside its payload, in a runtime-identity position. Null has none.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public TypeBinding? valueType
        {
            get => metadata?.valueType;
            set
            {
                if (value != null || metadata != null)
                    WritableMetadata().valueType = value;
            }
        }

        /// <summary>
        /// P127 §12.1. Where this row reads its type when it isn't a binding
        /// node and its declared type names a type parameter: an open
        /// container or a class row in a declared generic slot. Placed by
        /// the placement walk (<see cref="NeoTypeSources"/>), never copied to
        /// a row with another id.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public NeoTypeSource? typeSource
        {
            get => metadata?.typeSource;
            set
            {
                if (value != null || metadata != null)
                    WritableMetadata().typeSource = value;
                placedStamp = null;
            }
        }

        /// <summary>The bindings <see cref="typeSource"/> resolved to, keyed by the member it was read under.</summary>
        [JsonIgnore]
        internal (string memberId, IReadOnlyDictionary<string, TypeBinding>? stamp)? placedStamp
        {
            get => placedMemberId == null ? null : (placedMemberId, metadata?.placedBindings);
            set
            {
                placedMemberId = value?.memberId;
                if (metadata is not null || value?.stamp is not null)
                    WritableMetadata().placedBindings = value?.stamp;
            }
        }
        private string? placedMemberId;

        /// <summary>
        /// P127 §9.5. A stored Set's or Dictionary's comparer; absent for the
        /// collection's own default.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public NeoCollectionComparer? comparer
        {
            get => metadata?.comparer;
            set
            {
                if (value != null || metadata != null)
                    WritableMetadata().comparer = value;
            }
        }
    }

    /// <summary>
    /// P127 §1.3 / §12.1. Validates a value container's <c>valueType</c>: a
    /// closed binding in a runtime-identity position that a box may carry,
    /// absent on a null value and on a class row, beside a payload stored
    /// exactly as a field of the held type stores its value. The checks that
    /// need the export's types run where the row is placed
    /// (<see cref="NeoTypeRules.Box"/>).
    /// </summary>
    internal static class ValueTypeGuard
    {
        /// <summary>
        /// A box whose <c>valueType</c> is <c>float</c>, or a number
        /// declaration default, holds a stored float, so a symbol string is a
        /// number there (P127 §12.1). Rewrites it to its numeric token before
        /// shape dispatch picks a row type or Newtonsoft parses it.
        /// </summary>
        internal static void DecodeBoxedFloat(JObject carrier, JToken value)
        {
            // Boxed first: Newtonsoft's JValue(double) shares one box for
            // every zero, so it would drop -0's sign.
            if (value.Type == JTokenType.String)
                carrier["value"] = new JValue((object)NeoStoredFloat.DecodeSymbol(value.Value<string>()!));
        }

        /// <summary>An int has no -0 (P127 §12.1), so a boxed int's -0.0 reads as 0.</summary>
        private static void NormalizeIntZero(JObject carrier, string name)
        {
            if (carrier[name] is JValue { Type: JTokenType.Float } number && number.Value<double>() == 0)
                carrier[name] = new JValue(0L);
        }

        internal static void Validate(JObject carrier, string subject)
        {
            JProperty? property = carrier.Property("valueType");
            if (property is null || property.Value.Type == JTokenType.Null)
                return;
            if (property.Value is not JObject stored)
                throw new JsonSerializationException($"{subject} 'valueType' must be a type binding object.");
            TypeBinding binding = TypeBindings.Read(stored, $"{subject} 'valueType'");
            string? violation = TypeBindings.PositionViolation(binding, TypeBindingPosition.Identity);
            if (violation is not null)
                throw new JsonSerializationException($"{subject} 'valueType' {violation}.");
            TypeHead head = binding.Head!;
            violation = BoxViolation(binding);
            if (violation is not null)
                throw new JsonSerializationException($"{subject} 'valueType' {violation}.");
            string name = NeoTypeNames.Of(binding);
            if (carrier["classId"] is JValue { Type: JTokenType.String } classId)
                throw new JsonSerializationException($"{subject} has valueType '{name}' and classId '{classId}'; a box holds no class row.");
            JToken? value = carrier["value"];
            if (value is null || value.Type == JTokenType.Null)
                throw new JsonSerializationException($"{subject} holds null, which has no 'valueType'.");
            // A class row in an object slot is owned and carries no
            // valueType, so a class boxes the one class-typed payload: a
            // built-in comparer.
            if (head.Type == MemberKind.Class)
            {
                NeoStorablePayloads.ValidateHeldComparer(binding, value, $"{subject} BuiltInComparer payload");
                return;
            }
            // §1.3: the payload stores exactly as a field of the held type
            // stores its value; child rows are checked where they are placed.
            if (PayloadShapeViolation(binding, value) is string expected)
                throw new JsonSerializationException($"{subject} '{name}' payload must be {expected}, as a field of that type stores it.");
            switch (head.Type)
            {
                case MemberKind.Float:
                    DecodeBoxedFloat(carrier, value);
                    break;
                case MemberKind.Int:
                    if (!IsWholeNumber(value))
                        throw new JsonSerializationException($"{subject} 'int' payload must store an integer.");
                    if (!FitsInt32(value))
                        throw new JsonSerializationException($"{subject} 'int' payload must fit in an int32.");
                    NormalizeIntZero(carrier, "value");
                    break;
                case MemberKind.Vector2Int or MemberKind.Vector3Int when value is JObject vector:
                    if (IntFieldViolation(name, vector) is string fieldViolation)
                        throw new JsonSerializationException($"{subject} {fieldViolation}");
                    NormalizeIntZero(vector, "x");
                    NormalizeIntZero(vector, "y");
                    NormalizeIntZero(vector, "z");
                    break;
                case MemberKind.Object when head.ObjectType == NeoObjectTypeKind.Type:
                    NeoStorablePayloads.ValidateType(value, $"{subject} Type payload");
                    break;
                case MemberKind.Object when head.ObjectType == NeoObjectTypeKind.CultureInfo:
                    NeoStorablePayloads.ValidateCultureInfo(value, $"{subject} CultureInfo payload");
                    break;
                case MemberKind.Object when head.ObjectType == NeoObjectTypeKind.NumberFormatInfo:
                    NeoStorablePayloads.ValidateNumberFormatInfo(value, $"{subject} NumberFormatInfo payload");
                    break;
            }
        }

        /// <summary>
        /// Why a closed identity binding can't be a box's held type, or null
        /// (§1.3): no top-level nullable, no interface, <c>ValueType</c> or
        /// <c>Enum</c>, and no action at any depth.
        /// </summary>
        private static string? BoxViolation(TypeBinding binding)
        {
            TypeHead head = binding.Head!;
            if (!head.Required)
            {
                string held = NeoTypeNames.Of(binding.WithRequired(true));
                return $"is {NeoTypeNames.Of(binding)}; a non-null {held}? stores its {held} payload with that type";
            }
            if (head.Type == MemberKind.Interface)
                return $"names interface {NeoTypeNames.Of(binding)}; a box names its value's own type";
            if (head.Type == MemberKind.Object && head.ObjectType is NeoObjectTypeKind.ValueType or NeoObjectTypeKind.Enum)
                return $"names {NeoTypeNames.Head(head)}; a box names its value's own type";
            if (head.Type == MemberKind.Object && head.ObjectType == NeoObjectTypeKind.BuiltInComparer)
                return "names BuiltInComparer; a held comparer names its public system class";
            return NestedViolation(binding);
        }

        private static string? NestedViolation(TypeBinding binding)
        {
            TypeHead head = binding.Head!;
            if (head.Type == MemberKind.NSAction)
                return "names an action, which isn't a value";
            if (binding.Bindings is null)
                return null;
            foreach (KeyValuePair<string, TypeBinding> pair in binding.Bindings)
            {
                if (pair.Value.Kind == TypeBindingKind.Closed && NestedViolation(pair.Value) is string nested)
                    return $"at \"{pair.Key}\" {nested}";
            }
            return null;
        }

        private static bool IsWholeNumber(JToken value)
        {
            if (value.Type == JTokenType.Integer)
                return true;
            if (value.Type != JTokenType.Float)
                return false;
            double number = value.Value<double>();
            return !double.IsInfinity(number) && Math.Floor(number) == number;
        }

        private static bool FitsInt32(JToken value)
        {
            double number = value.Value<double>();
            return number >= int.MinValue && number <= int.MaxValue;
        }

        /// <summary>
        /// The first int vector field that is no int32, worded as the server's
        /// leaf field check words it (P127 §12.1); null when every field fits.
        /// </summary>
        private static string? IntFieldViolation(string leaf, JObject vector)
        {
            foreach (JProperty field in vector.Properties())
            {
                if (!IsWholeNumber(field.Value))
                    return $"{leaf} field \"{field.Name}\" must be a whole number, not {SpellNumber(field.Value)}.";
                if (!FitsInt32(field.Value))
                    return $"{leaf} field \"{field.Name}\" must fit in an int32, not {SpellNumber(field.Value)}.";
            }
            return null;
        }

        private static string SpellNumber(JToken value) => value.Type == JTokenType.Float
            ? value.Value<double>().ToString("R", CultureInfo.InvariantCulture)
            : value.ToString();

        /// <summary>
        /// The stored shape a field of <paramref name="binding"/>'s top-level
        /// type has, when <paramref name="value"/> lacks it; null when it fits.
        /// </summary>
        private static string? PayloadShapeViolation(TypeBinding binding, JToken value)
        {
            TypeHead head = binding.Head!;
            switch (head.Type)
            {
                case MemberKind.Float:
                    return NeoStoredFloat.IsStoredFloat(value)
                        ? null
                        : "a finite number or one of \"NaN\", \"Infinity\", \"-Infinity\" and \"-0\"";
                case MemberKind.Decimal:
                case MemberKind.String:
                    return value.Type == JTokenType.String ? null : "a string";
                case MemberKind.Bool:
                    return value.Type == JTokenType.Boolean ? null : "a boolean";
                case MemberKind.Vector2:
                case MemberKind.Vector2Int:
                    return NeoVector2ValueConverter.LooksLikeVector2Value(value) ? null : "an {x, y} record";
                case MemberKind.Vector3:
                case MemberKind.Vector3Int:
                    return NeoVector3ValueConverter.LooksLikeVector3Value(value) ? null : "an {x, y, z} record";
                case MemberKind.Color:
                    return NeoColorValueConverter.LooksLikeColorValue(value) ? null : "an {r, g, b, a} record";
                case MemberKind.Sprite:
                    return value["fileId"]?.Type == JTokenType.String
                        && value["sliceIndex"]?.Type is JTokenType.Integer or JTokenType.Float
                        ? null
                        : "a {fileId, sliceIndex} record";
                case MemberKind.Audio:
                    return value["fileId"]?.Type == JTokenType.String ? null : "a {fileId} record";
                case MemberKind.DialogueLookup:
                    return IsIdArray(value, -1) ? null : "an array of dialogue ids";
                // §1.1: new object() has no payload.
                case MemberKind.Object when head.ObjectType is null:
                    return value is JObject { Count: 0 } ? null : "the empty record {}";
                case MemberKind.Enum:
                    return IsIdArray(value, -1) ? null : "an array of option ids";
                case MemberKind.Tuple:
                    {
                        int arity = binding.Bindings!.Count;
                        return IsIdArray(value, arity) ? null : $"an array of {arity} element value ids";
                    }
                case MemberKind.List:
                case MemberKind.Set:
                    return IsIdArray(value, -1) ? null : "an array of ids";
                case MemberKind.Dictionary:
                    return value is JObject entries && HasStringValues(entries)
                        ? null
                        : "a record of entry value ids";
                // A Reference<T> field is a single-select Lookup, which
                // stores its target as a selection array, never a bare id.
                case MemberKind.Reference:
                    return IsIdArray(value, -1) && ((JArray)value).Count <= 1
                        ? null
                        : "an array of at most one target value id";
                case MemberKind.NSDelegate:
                    return NeoDelegateValueConverter.LooksLikeValue(value) ? null : "a stored delegate value";
                default:
                    return null;
            }
        }

        /// <summary>An array of string ids, of <paramref name="length"/> unless it is negative.</summary>
        private static bool HasStringValues(JObject entries)
        {
            foreach (var entry in entries.Properties())
                if (entry.Value.Type != JTokenType.String)
                    return false;
            return true;
        }

        private static bool IsIdArray(JToken value, int length)
        {
            if (value is not JArray ids || length >= 0 && ids.Count != length)
                return false;
            foreach (JToken id in ids)
            {
                if (id.Type != JTokenType.String)
                    return false;
            }
            return true;
        }
    }

    /// <summary>
    /// P43 §1 — enforces the value-container discriminated union on read.
    /// Exactly one variant is present: a literal default stores <c>value</c>
    /// (and optionally <c>classId</c>); a computed default stores <c>init</c>
    /// and neither of the other two.
    /// </summary>
    internal static class InitializerVariantGuard
    {
        internal static void RejectConflictingVariant(JObject carrier, string subject)
        {
            if (carrier.Property("init") is null)
                return;
            if (IsPresent(carrier["value"]))
            {
                throw new JsonSerializationException(
                    $"{subject} carries both 'value' and 'init'. A computed default stores its "
                    + "initializer and no baked value; run `neo pull` and `neo export`.");
            }
            if (IsPresent(carrier["classId"]))
            {
                throw new JsonSerializationException(
                    $"{subject} carries both 'classId' and 'init'. The concrete class of a computed "
                    + "default comes from evaluating it; run `neo pull` and `neo export`.");
            }
            if (IsPresent(carrier["constructorArgs"]))
            {
                throw new JsonSerializationException(
                    $"{subject} carries both 'constructorArgs' and 'init'. Constructor arguments "
                    + "belong only to a materialized instance; run `neo pull` and `neo export`.");
            }
        }

        private static bool IsPresent(JToken? token)
        {
            return token is not null
                && token.Type != JTokenType.Null
                && token.Type != JTokenType.Undefined;
        }
    }

    /// <summary>
    /// P61 §3 — validates the creation-data half of a materialized class
    /// instance. <c>constructorArgs</c> is never an alternative value variant:
    /// it supplements an already-materialized object row with a concrete class.
    /// </summary>
    internal static class ConstructorArgsGuard
    {
        internal static void Validate(JObject carrier, string subject)
        {
            JProperty? property = carrier.Property("constructorArgs");
            JProperty? constructorProperty = carrier.Property("instanceConstructorId");
            bool carriesVariant = carrier["instanceVariantId"]?.Type == JTokenType.String;
            bool carriesVariantRow =
                carrier["instanceVariantRowValueId"]?.Type == JTokenType.String;
            if (carriesVariantRow && !carriesVariant)
            {
                throw new JsonSerializationException(
                    $"{subject} carries 'instanceVariantRowValueId' without 'instanceVariantId'. Run `neo pull` and `neo export`.");
            }
            bool carriesAppliedVariant =
                carrier["instanceAppliedVariantId"]?.Type == JTokenType.String;
            bool carriesAppliedVariantRow =
                carrier["instanceAppliedVariantRowValueId"]?.Type == JTokenType.String;
            if (carriesAppliedVariantRow && !carriesAppliedVariant)
            {
                throw new JsonSerializationException(
                    $"{subject} carries 'instanceAppliedVariantRowValueId' without 'instanceAppliedVariantId'. Run `neo pull` and `neo export`.");
            }
            if (property is null || property.Value.Type == JTokenType.Null)
            {
                if (constructorProperty?.Value.Type == JTokenType.String)
                {
                    throw new JsonSerializationException(
                        $"{subject} names a constructor without a 'constructorArgs' object. Run `neo pull` and `neo export`.");
                }
                return;
            }
            if (constructorProperty is null && !carriesVariant)
            {
                throw new JsonSerializationException(
                    $"{subject} carries 'constructorArgs' without a constructor or variant discriminator. Run `neo pull` and `neo export`.");
            }
            if (property.Value is not JObject args)
            {
                throw new JsonSerializationException(
                    $"{subject} has invalid 'constructorArgs'. Evaluated constructor arguments must be an object keyed by parameter id.");
            }
            if (carrier["value"] is not JObject)
            {
                throw new JsonSerializationException(
                    $"{subject} carries 'constructorArgs' without a materialized class 'value' object. Run `neo pull` and `neo export`.");
            }
            if (carrier["classId"]?.Type != JTokenType.String
                || string.IsNullOrWhiteSpace(carrier.Value<string>("classId")))
            {
                throw new JsonSerializationException(
                    $"{subject} carries 'constructorArgs' without a concrete 'classId'. Run `neo pull` and `neo export`.");
            }
            foreach (JProperty argument in args.Properties())
            {
                if (string.IsNullOrWhiteSpace(argument.Name))
                {
                    throw new JsonSerializationException(
                        $"{subject} has an empty constructor parameter id in 'constructorArgs'. Run `neo pull` and `neo export`.");
                }
            }
            if (constructorProperty?.Value.Type == JTokenType.Null
                && args.HasValues)
            {
                throw new JsonSerializationException(
                    $"{subject} carries arguments for the implicit parameterless constructor. Run `neo pull` and `neo export`.");
            }
        }
    }

    /// <summary>
    /// Typed embedded-carrier intermediate. Concrete shapes extend this
    /// with the already-nullable <typeparamref name="TValue"/> — e.g.
    /// <c>NumberMemberValueBase : MemberValueBase&lt;double?&gt;</c>.
    /// </summary>
    public abstract class MemberValueBase<TValue>
        : MemberValueBase, IMemberValueBase<TValue>
    {
        public TValue? value { get; set; } = default!;
    }

    /// <summary>
    /// Carrier for a Null / NSProperty default-value. Typed
    /// <c>object?</c> so it slots into <see cref="Member{TValue}"/>
    /// for <see cref="NullMember"/> and <see cref="NSPropertyMember"/>
    /// (whose stored value is conceptually always null but still needs
    /// to fit the typed <c>defaultValue</c> field).
    /// </summary>
    public class NullMemberValueBase : MemberValueBase<object?>
    {
    }

    /// <summary>Carrier for a Bool <see cref="Member.defaultValue"/>.</summary>
    public class BoolMemberValueBase : MemberValueBase<bool?>
    {
    }

    /// <summary>
    /// Carrier for an Int / Float <see cref="Member.defaultValue"/>.
    /// Stored as <c>double?</c> to round-trip both Int and Float without
    /// loss; cast via the parent member's <c>kind</c>.
    /// </summary>
    public class NumberMemberValueBase : MemberValueBase<double?>
    {
        /// <summary>
        /// Writes through the stored float codec, so NaN, the infinities and
        /// <c>-0</c> write as their symbol strings (P127 §12.1). An int never
        /// holds one.
        /// </summary>
        [JsonConverter(typeof(NeoStoredNumberJsonConverter))]
        public new double? value
        {
            get => base.value;
            set => base.value = value;
        }
    }

    /// <summary>Carrier for a String <see cref="Member.defaultValue"/>.</summary>
    public class StringMemberValueBase : MemberValueBase<string?>
    {
        public NeoStringLocalizationMode? neoLocalizationMode;
    }

    /// <summary>Carrier for a List / Enum / Lookup <see cref="Member.defaultValue"/>.</summary>
    public class ArrayMemberValueBase : MemberValueBase<string[]?>
    {
    }

    /// <summary>Carrier for a Dictionary / Class <see cref="Member.defaultValue"/>.</summary>
    public class ObjectMemberValueBase : MemberValueBase<Dictionary<string, string>?>
    {
        /// <summary>
        /// P127 §12.1: a class default's stamp, for a class its interface
        /// slot leaves open (#2556). Absent when the slot spells or
        /// determines the class's arguments.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        [JsonConverter(typeof(GenericBindingsStampConverter))]
        public Dictionary<string, TypeBinding>? genericBindings
        {
            get; set;
        }
    }

    /// <summary>Carrier for an NSDelegate declaration default.</summary>
    public class DelegateMemberValueBase : MemberValueBase<NeoDelegateValue?>
    {
    }

    /// <summary>
    /// Carrier for an NSAction declaration default — the authored listener
    /// set. An absent default means the empty set (P62 §2.1).
    /// </summary>
    public class ActionMemberValueBase : MemberValueBase<NeoActionValue?>
    {
    }

    /// <summary>Carrier for an Audio file <see cref="Member.defaultValue"/>.</summary>
    public class FileMemberValueBase : MemberValueBase<FileValue?>
    {
    }

    /// <summary>Carrier for a Sprite <see cref="Member.defaultValue"/>.</summary>
    public class SpriteMemberValueBase : MemberValueBase<SpriteValue?>
    {
    }

    /// <summary>
    /// Carrier for a Variant member's declaration default — the authored
    /// `{classId, variantId}` selection (P67 §6).
    /// </summary>
    public class VariantMemberValueBase : MemberValueBase<VariantRefValue?>
    {
    }

    [JsonConverter(typeof(NeoVector2ValueConverter))]
    public class NeoVector2Value
    {
        /// <summary>
        /// The detached NeoScript object whose slot holds this value, so a
        /// field write through it can find its row once that object
        /// materializes. Evaluator bookkeeping; never serialized.
        /// </summary>
        internal object? detachedOwner;
        [JsonConverter(typeof(NeoStoredNumberJsonConverter))]
        public double x
        {
            get; set;
        }
        [JsonConverter(typeof(NeoStoredNumberJsonConverter))]
        public double y
        {
            get; set;
        }
    }

    [JsonConverter(typeof(NeoVector3ValueConverter))]
    public class NeoVector3Value : NeoVector2Value
    {
        [JsonConverter(typeof(NeoStoredNumberJsonConverter))]
        public double z
        {
            get; set;
        }
    }

    /// <summary>
    /// RGBA color payload — four floats, each a finite number in
    /// <c>[0, 1]</c>. Maps 1:1 onto <c>UnityEngine.Color</c> with no
    /// scaling (specs/color-member.md decision 1).
    /// </summary>
    [JsonConverter(typeof(NeoColorValueConverter))]
    public class NeoColorValue
    {
        /// <summary>
        /// The detached NeoScript object whose slot holds this value, so a
        /// field write through it can find its row once that object
        /// materializes. Evaluator bookkeeping; never serialized.
        /// </summary>
        internal object? detachedOwner;
        [JsonConverter(typeof(NeoStoredNumberJsonConverter))]
        public float r
        {
            get; set;
        }
        [JsonConverter(typeof(NeoStoredNumberJsonConverter))]
        public float g
        {
            get; set;
        }
        [JsonConverter(typeof(NeoStoredNumberJsonConverter))]
        public float b
        {
            get; set;
        }
        [JsonConverter(typeof(NeoStoredNumberJsonConverter))]
        public float a
        {
            get; set;
        }
    }

    /// <summary>
    /// P127 §12.1. Carrier for a default whose object payload holds
    /// non-string fields: a <c>CultureInfo</c>, <c>NumberFormatInfo</c> or
    /// <c>BuiltInComparer</c> payload. Kept as raw JSON.
    /// </summary>
    public class PayloadMemberValueBase : MemberValueBase<JObject?>
    {
    }

    /// <summary>Carrier for Vector2 / Vector2Int defaults.</summary>
    public class Vector2MemberValueBase : MemberValueBase<NeoVector2Value?>
    {
    }

    /// <summary>Carrier for Vector3 / Vector3Int defaults.</summary>
    public class Vector3MemberValueBase : MemberValueBase<NeoVector3Value?>
    {
    }

    /// <summary>Carrier for Color defaults.</summary>
    public class ColorMemberValueBase : MemberValueBase<NeoColorValue?>
    {
    }

    /// <summary>
    /// P42 decision D10 — a <c>~partial</c> structured-leaf envelope is legal
    /// <b>only</b> inside an animation override graph, and the position is
    /// statically knowable rather than inferred from the value's shape or the
    /// member's kind. A <see cref="Member.defaultValue"/> is never an override
    /// graph, so an envelope there is invalid data and is rejected by name.
    ///
    /// <para>There is deliberately no <c>PartialLeafMemberValueBase</c> carrier
    /// to hold one. An earlier revision declared it "so an envelope reaching
    /// the embedded-carrier converter resolves to a row that can report a
    /// precise error" — but nothing raised that error, so the envelope was
    /// swallowed: a stray <c>~partial</c> under a Sprite declaration
    /// deserialized into a <see cref="SpriteValue"/> with a null
    /// <c>fileId</c>, i.e. silently became "no value". The error is raised
    /// here instead, which leaves the carrier with nothing to carry.</para>
    /// </summary>
    internal static class PartialLeafPositionGuard
    {
        /// <summary>
        /// Rejects a <c>~partial</c> envelope sitting in the <c>value</c> of a
        /// declaration-default carrier. <paramref name="carrier"/> is the
        /// <see cref="MemberValueBase"/> JSON object; <paramref name="subject"/>
        /// names the position for the message.
        /// </summary>
        internal static void RejectDefaultCarrier(JObject? carrier, string subject)
        {
            if (carrier is null)
                return;
            if (!NeoPartialLeafValue.IsEnvelope(carrier["value"]))
                return;
            throw new JsonSerializationException(
                $"{subject} holds a '{NeoPartialLeafValue.EnvelopeKey}' structured-leaf "
                + "value. A partial value is legal only inside an animation override graph "
                + "(the Overrides subtree of a frame or a child override), never in a "
                + "member declaration default; declare a whole value instead.");
        }

        /// <summary>
        /// Same rule, reached from <c>MemberConverter</c> where the member's
        /// own JSON is in hand — so the message can name the member and its
        /// kind, which is what decision D10 asks for. Runs before the member's
        /// fields are populated, so it wins over the carrier-level check.
        /// </summary>
        internal static void RejectMemberDeclarationDefault(JObject member, Type concrete)
        {
            if (member["defaultValue"] is not JObject carrier)
                return;
            RejectDefaultCarrier(carrier, DescribeMember(member, concrete));
        }

        private static string DescribeMember(JObject member, Type concrete)
        {
            string? name = member.Value<string>("name");
            string? id = member.Value<string>("id");
            string named = name is null ? NeoDiagnostic.NameOf(concrete) : $"{NeoDiagnostic.NameOf(concrete)} '{name}'";
            return id is null
                ? $"The default value of {named}"
                : $"The default value of {named} ({id})";
        }
    }

    public class NeoVector2ValueConverter : JsonConverter
    {
        public override bool CanConvert(Type objectType)
        {
            return objectType == typeof(NeoVector2Value);
        }

        public override bool CanWrite => false;

        public override object ReadJson(
            JsonReader reader,
            Type objectType,
            object? existingValue,
            JsonSerializer serializer)
        {
            var obj = NeoJsonObjectReader.Read(reader);
            if (!LooksLikeVector2Value(obj))
            {
                throw new JsonSerializationException(
                    "Vector2 value must have exactly numeric 'x' and 'y' fields.");
            }
            return new NeoVector2Value
            {
                x = ReadStoredFloat(obj, "x"),
                y = ReadStoredFloat(obj, "y"),
            };
        }

        public override void WriteJson(
            JsonWriter writer,
            object? value,
            JsonSerializer serializer)
        {
            throw new NotImplementedException(
                "NeoVector2ValueConverter is read-only; default serialization handles writes.");
        }

        internal static bool LooksLikeVector2Value(JToken token)
        {
            if (token.Type != JTokenType.Object)
                return false;
            // P42: a `~partial` envelope is never a whole value, whatever
            // else it carries. The exact-count rule below already excludes
            // the canonical one-key envelope; this makes the exclusion
            // explicit rather than incidental.
            if (NeoPartialLeafValue.IsEnvelope(token))
                return false;
            var obj = (JObject)token;
            return obj.Count == 2 && NeoStoredFloat.IsStoredFloat(obj["x"]) && NeoStoredFloat.IsStoredFloat(obj["y"]);
        }

        /// <summary>
        /// Reads a vector component as a stored float (P127 §12.1): a finite
        /// number, or <c>"NaN"</c>, <c>"Infinity"</c>, <c>"-Infinity"</c> or
        /// <c>"-0"</c>.
        /// </summary>
        internal static double ReadStoredFloat(JObject obj, string key)
        {
            var token = obj[key] ?? throw new JsonSerializationException(
                $"Vector value is missing '{key}'.");
            if (!NeoStoredFloat.TryDecode(token, out double value))
            {
                throw new JsonSerializationException(
                    $"Vector component '{key}' must be a finite number or one of \"NaN\", \"Infinity\", \"-Infinity\" and \"-0\".");
            }
            return value;
        }
    }

    public class NeoVector3ValueConverter : JsonConverter
    {
        public override bool CanConvert(Type objectType)
        {
            return objectType == typeof(NeoVector3Value);
        }

        public override bool CanWrite => false;

        public override object ReadJson(
            JsonReader reader,
            Type objectType,
            object? existingValue,
            JsonSerializer serializer)
        {
            var obj = NeoJsonObjectReader.Read(reader);
            if (!LooksLikeVector3Value(obj))
            {
                throw new JsonSerializationException(
                    "Vector3 value must have exactly numeric 'x', 'y', and 'z' fields.");
            }
            return new NeoVector3Value
            {
                x = NeoVector2ValueConverter.ReadStoredFloat(obj, "x"),
                y = NeoVector2ValueConverter.ReadStoredFloat(obj, "y"),
                z = NeoVector2ValueConverter.ReadStoredFloat(obj, "z"),
            };
        }

        public override void WriteJson(
            JsonWriter writer,
            object? value,
            JsonSerializer serializer)
        {
            throw new NotImplementedException(
                "NeoVector3ValueConverter is read-only; default serialization handles writes.");
        }

        internal static bool LooksLikeVector3Value(JToken token)
        {
            if (token.Type != JTokenType.Object)
                return false;
            // P42: see NeoVector2ValueConverter.LooksLikeVector2Value.
            if (NeoPartialLeafValue.IsEnvelope(token))
                return false;
            var obj = (JObject)token;
            return obj.Count == 3
                && NeoStoredFloat.IsStoredFloat(obj["x"])
                && NeoStoredFloat.IsStoredFloat(obj["y"])
                && NeoStoredFloat.IsStoredFloat(obj["z"]);
        }
    }

    /// <summary>
    /// Strict read converter for <see cref="NeoColorValue"/> (mirrors
    /// <see cref="NeoVector2ValueConverter"/>): the wire value must be an
    /// object with <b>exactly</b> the keys <c>r</c>/<c>g</c>/<c>b</c>/<c>a</c>,
    /// each a finite number in <c>[0, 1]</c>. Each failure throws its own
    /// distinct message. Read-only — default serialization handles writes.
    /// </summary>
    public class NeoColorValueConverter : JsonConverter
    {
        public override bool CanConvert(Type objectType)
        {
            return objectType == typeof(NeoColorValue);
        }

        public override bool CanWrite => false;

        public override object ReadJson(
            JsonReader reader,
            Type objectType,
            object? existingValue,
            JsonSerializer serializer)
        {
            var obj = NeoJsonObjectReader.Read(reader);
            if (obj.Count != 4)
            {
                throw new JsonSerializationException(
                    "Color value must have exactly the numeric fields 'r', 'g', 'b', and 'a'.");
            }
            return new NeoColorValue
            {
                r = ReadColorComponent(obj, "r"),
                g = ReadColorComponent(obj, "g"),
                b = ReadColorComponent(obj, "b"),
                a = ReadColorComponent(obj, "a"),
            };
        }

        public override void WriteJson(
            JsonWriter writer,
            object? value,
            JsonSerializer serializer)
        {
            throw new NotImplementedException(
                "NeoColorValueConverter is read-only; default serialization handles writes.");
        }

        internal static bool LooksLikeColorValue(JToken token)
        {
            if (token.Type != JTokenType.Object)
                return false;
            // P42: see NeoVector2ValueConverter.LooksLikeVector2Value.
            if (NeoPartialLeafValue.IsEnvelope(token))
                return false;
            var obj = (JObject)token;
            return obj.Count == 4
                && IsColorComponent(obj["r"])
                && IsColorComponent(obj["g"])
                && IsColorComponent(obj["b"])
                && IsColorComponent(obj["a"]);
        }

        /// <summary>
        /// Reads a colour channel. A channel is a stored float (P127 §12.1)
        /// in <c>[0, 1]</c>, so <c>"-0"</c> passes where <c>0</c> does and
        /// <c>"NaN"</c> and the infinities are refused.
        /// </summary>
        internal static float ReadColorComponent(JObject obj, string key)
        {
            var token = obj[key];
            if (token is null)
            {
                throw new JsonSerializationException(
                    $"Color value is missing '{key}'.");
            }
            if (!NeoStoredFloat.TryDecode(token, out double raw))
            {
                bool numeric = token.Type == JTokenType.Integer || token.Type == JTokenType.Float;
                throw new JsonSerializationException(numeric
                    ? $"Color component '{key}' must be a finite number."
                    : $"Color component '{key}' must be a number.");
            }
            var value = (float)raw;
            if (float.IsNaN(value) || float.IsInfinity(value))
            {
                throw new JsonSerializationException(
                    $"Color component '{key}' must be a finite number.");
            }
            if (value < 0f)
            {
                throw new JsonSerializationException(
                    $"Color component '{key}' must not be less than 0.");
            }
            if (value > 1f)
            {
                throw new JsonSerializationException(
                    $"Color component '{key}' must not be greater than 1.");
            }
            return value;
        }

        private static bool IsColorComponent(JToken? token)
        {
            if (!NeoStoredFloat.TryDecode(token, out double raw))
                return false;
            var value = (float)raw;
            if (float.IsNaN(value) || float.IsInfinity(value))
                return false;
            return value >= 0f && value <= 1f;
        }
    }

    // -------------------------------------------------------------------------
    // P42 — partial structured-leaf values.
    // -------------------------------------------------------------------------

    /// <summary>
    /// The payload of a <b>partial</b> structured-leaf value row (P42
    /// decision D1). On the wire it is an explicit envelope:
    ///
    /// <code>
    /// { "~partial": { "sliceIndex": 1 } }
    /// </code>
    ///
    /// <para>A row holding a <b>full</b> value is unchanged —
    /// <c>{"fileId":…,"sliceIndex":…}</c>, <c>{"x":…,"y":…,"z":…}</c>,
    /// <c>{"r":…,"g":…,"b":…,"a":…}</c>. The envelope exists because
    /// <c>ResolveByShape</c> picks a row type from JSON shape alone, with no
    /// member kind in hand: a bare <c>{"fileId":"…"}</c> sprite partial is
    /// byte-identical to a whole Audio/File value, and <c>{"sliceIndex":1}</c>
    /// or <c>{"y":0.25}</c> matches no probe at all. One discriminating key
    /// makes the signal unambiguous without changing any existing row's
    /// bytes.</para>
    ///
    /// <para>An empty envelope (<c>{"~partial":{}}</c>) is legal and means
    /// "no change".</para>
    ///
    /// <para>This is a plain data row and performs <b>no</b> resolution: it
    /// answers exactly two questions cheaply — <see cref="FieldKeys"/> ("which
    /// fields do you write", in wire order) and the <c>TryGet*</c> family
    /// ("what is the value for field K"). It deliberately does not know which
    /// field names are legal for which member kind, because the kind is not
    /// available at this layer; per-kind key validation (Sprite =
    /// <c>fileId</c>/<c>sliceIndex</c>; Vector2(Int) = <c>x</c>/<c>y</c>;
    /// Vector3(Int) = <c>x</c>/<c>y</c>/<c>z</c>; Color =
    /// <c>r</c>/<c>g</c>/<c>b</c>/<c>a</c>) and the colour channel
    /// <c>[0, 1]</c> range rule (P42 decision D2 — <b>rejected</b>, never
    /// clamped) belong to the kind-aware consumer.</para>
    ///
    /// <para>Field values are held as their original JSON tokens so a row
    /// that is read and re-written is byte-stable: an integer stays an
    /// integer, key order is preserved.</para>
    /// </summary>
    [JsonConverter(typeof(NeoPartialLeafValueConverter))]
    public sealed class NeoPartialLeafValue
    {
        /// <summary>
        /// The single discriminating wire key, <c>"~partial"</c>. The
        /// <c>~</c> prefix is load-bearing twice over:
        ///
        /// <para>It cannot collide with an authored key. A schema key, a
        /// member name and a structured-leaf field key are all identifiers,
        /// and <c>~</c> is not an identifier character in NeoScript or in
        /// <c>.neo</c> source, so no author can write a record whose own key
        /// is this one.</para>
        ///
        /// <para>It must not be <c>$</c>. Convex reserves the <c>$</c> prefix
        /// for object field names and refuses such a key before a request
        /// leaves the process, so a <c>$partial</c> spelling made the envelope
        /// untransmittable. <c>~</c> is printable ASCII (0x7E), inside the
        /// range Convex accepts, and reserved by nothing. Export schema 28 is
        /// the gate that stops an older SDK from silently reading a
        /// new-spelling envelope as a plain object row.</para>
        /// </summary>
        public const string EnvelopeKey = "~partial";

        /// <summary>
        /// The field tokens in wire order. Only scalars live here (string,
        /// finite number, or null) — enforced on read by
        /// <see cref="FromEnvelope"/> and by the setters.
        /// </summary>
        private readonly JObject fields;

        private string[]? keyCache;

        /// <summary>Creates an empty envelope — the "no change" form.</summary>
        public NeoPartialLeafValue()
        {
            fields = new JObject();
        }

        private NeoPartialLeafValue(JObject fields)
        {
            this.fields = fields;
        }

        /// <summary>Number of fields this partial writes.</summary>
        public int FieldCount => fields.Count;

        /// <summary>True for <c>{"~partial":{}}</c> — writes nothing.</summary>
        public bool IsEmpty => fields.Count == 0;

        /// <summary>
        /// The field names this partial writes, in wire order. Cached; the
        /// cache is dropped by any mutation.
        /// </summary>
        public IReadOnlyList<string> FieldKeys
        {
            get
            {
                if (keyCache is null)
                {
                    var keys = new string[fields.Count];
                    var index = 0;
                    foreach (var property in fields.Properties())
                    {
                        keys[index++] = property.Name;
                    }
                    keyCache = keys;
                }
                return keyCache;
            }
        }

        /// <summary>True when <paramref name="key"/> is written by this partial.</summary>
        public bool HasField(string key) => fields.Property(key) is not null;

        /// <summary>
        /// True when <paramref name="key"/> is written and its value is JSON
        /// null. Distinct from "absent" — an absent field is left alone, an
        /// explicit null is a write.
        /// </summary>
        public bool IsNullField(string key)
        {
            return fields.Property(key)?.Value.Type == JTokenType.Null;
        }

        /// <summary>
        /// Reads <paramref name="key"/> as a string. False when the field is
        /// absent, null, or not a string.
        /// </summary>
        public bool TryGetString(string key, out string? value)
        {
            value = null;
            var token = fields.Property(key)?.Value;
            if (token is null || token.Type != JTokenType.String)
                return false;
            value = token.Value<string>();
            return true;
        }

        /// <summary>
        /// Reads <paramref name="key"/> as a double. False when the field is
        /// absent or not a number.
        /// </summary>
        public bool TryGetDouble(string key, out double value)
        {
            value = 0d;
            var token = fields.Property(key)?.Value;
            if (token is null)
                return false;
            if (token.Type != JTokenType.Integer && token.Type != JTokenType.Float)
            {
                return false;
            }
            value = token.Value<double>();
            return true;
        }

        /// <summary>
        /// Reads <paramref name="key"/> as a float, for float-vector and colour
        /// channels: a number or a stored float symbol (P127 §12.1). False
        /// when the field is absent or neither.
        /// </summary>
        public bool TryGetSingle(string key, out float value)
        {
            value = 0f;
            if (!NeoStoredFloat.TryDecode(fields.Property(key)?.Value, out double raw))
                return false;
            value = (float)raw;
            return true;
        }

        /// <summary>
        /// Reads <paramref name="key"/> as an int — the type of
        /// <see cref="SpriteValue.sliceIndex"/>. False when the field is
        /// absent, not a number, fractional, or outside the int range.
        /// </summary>
        public bool TryGetInt32(string key, out int value)
        {
            value = 0;
            if (!TryGetDouble(key, out double raw))
                return false;
            if (raw < int.MinValue || raw > int.MaxValue)
                return false;
            if (raw != System.Math.Floor(raw))
                return false;
            value = (int)raw;
            return true;
        }

        /// <summary>Writes (or overwrites) a string field. A null value writes JSON null.</summary>
        public void SetString(string key, string? value)
        {
            SetToken(key, value is null ? JValue.CreateNull() : new JValue(value));
        }

        /// <summary>
        /// Writes (or overwrites) a fractional number field as a stored
        /// float (P127 §12.1), so NaN, the infinities and <c>-0</c> write as
        /// their symbol strings.
        /// </summary>
        public void SetDouble(string key, double value)
        {
            SetToken(key, NeoStoredFloat.Encode(value));
        }

        /// <summary>
        /// Writes (or overwrites) an integral number field. Kept separate
        /// from <see cref="SetDouble"/> so <c>sliceIndex</c> re-serializes as
        /// <c>1</c> rather than <c>1.0</c>.
        /// </summary>
        public void SetInt32(string key, int value)
        {
            SetToken(key, new JValue((long)value));
        }

        /// <summary>Removes a field. True when one was present.</summary>
        public bool RemoveField(string key)
        {
            var removed = fields.Remove(key);
            if (removed)
                keyCache = null;
            return removed;
        }

        /// <summary>Deep copy — the row layer hands out no shared mutable state.</summary>
        public NeoPartialLeafValue Clone()
        {
            return new NeoPartialLeafValue((JObject)fields.DeepClone());
        }

        private void SetToken(string key, JValue token)
        {
            if (fields.Property(key) is JProperty existing)
            {
                existing.Value = token;
                return;
            }
            fields.Add(key, token);
            keyCache = null;
        }

        /// <summary>
        /// Shape probe used by both <c>ResolveByShape</c> implementations and
        /// as a negative guard on every other object probe.
        ///
        /// <para>Deliberately looser than <see cref="FromEnvelope"/>: it
        /// claims anything that is recognisably an <i>attempted</i> envelope —
        /// a <c>~partial</c> key whose value is an object, or a <c>~partial</c>
        /// key standing alone — so a malformed envelope lands on the partial
        /// row and is rejected there by name, instead of falling through to
        /// <c>ObjectMemberValue</c> and failing later with a Newtonsoft
        /// message about dictionaries.</para>
        ///
        /// <para>The "or standing alone" half is what keeps a Dictionary value
        /// row that happens to contain a <c>~partial</c> <b>string</b> entry
        /// alongside others resolving exactly as it did before P42 — dictionary
        /// and class rows are <c>Dictionary&lt;string, string&gt;</c>, so their
        /// entries are never objects.</para>
        /// </summary>
        internal static bool IsEnvelope(JToken? token)
        {
            if (token is not JObject obj)
                return false;
            var property = obj.Property(EnvelopeKey);
            if (property is null)
                return false;
            return property.Value.Type == JTokenType.Object || obj.Count == 1;
        }

        /// <summary>
        /// Validates and materializes an envelope. The member kind is not
        /// available here, so this checks the <b>shape</b> only: exactly one
        /// <c>~partial</c> key whose value is an object of scalars.
        /// </summary>
        internal static NeoPartialLeafValue FromEnvelope(JObject envelope)
        {
            if (envelope.Count != 1 || envelope.Property(EnvelopeKey) is null)
            {
                throw new JsonSerializationException(
                    "Partial structured-leaf value must be an object with exactly one "
                    + $"'{EnvelopeKey}' key; found {DescribeKeys(envelope)}.");
            }
            var inner = envelope.Property(EnvelopeKey)!.Value;
            if (inner.Type != JTokenType.Object)
            {
                throw new JsonSerializationException(
                    $"Partial structured-leaf value '{EnvelopeKey}' must be an object of "
                    + "scalar field values.");
            }
            var copied = new JObject();
            foreach (var property in ((JObject)inner).Properties())
            {
                ValidateScalarField(property);
                copied.Add(property.Name, property.Value.DeepClone());
            }
            return new NeoPartialLeafValue(copied);
        }

        /// <summary>
        /// Writes the envelope back exactly as read — same key order, same
        /// numeric token types — so a row that round-trips is byte-stable.
        /// </summary>
        internal void WriteEnvelope(JsonWriter writer)
        {
            writer.WriteStartObject();
            writer.WritePropertyName(EnvelopeKey);
            fields.WriteTo(writer);
            writer.WriteEndObject();
        }

        private static void ValidateScalarField(JProperty property)
        {
            switch (property.Value.Type)
            {
                case JTokenType.String:
                case JTokenType.Null:
                    return;
                case JTokenType.Integer:
                case JTokenType.Float:
                    var number = property.Value.Value<double>();
                    if (double.IsNaN(number) || double.IsInfinity(number))
                    {
                        throw new JsonSerializationException(
                            $"Partial structured-leaf field '{property.Name}' must be a "
                            + "finite number.");
                    }
                    return;
                default:
                    throw new JsonSerializationException(
                        $"Partial structured-leaf field '{property.Name}' must be a string "
                        + "or a number.");
            }
        }

        private static string DescribeKeys(JObject envelope)
        {
            if (envelope.Count == 0)
                return "no keys";
            var names = new List<string>(envelope.Count);
            foreach (var property in envelope.Properties())
            {
                names.Add($"'{property.Name}'");
            }
            return string.Join(", ", names.ToArray());
        }
    }

    /// <summary>
    /// Read/write converter for <see cref="NeoPartialLeafValue"/>. Unlike the
    /// vector and colour converters this one <b>does</b> write — the envelope
    /// shape is not what default Newtonsoft serialization would emit, and the
    /// round-trip has to be byte-stable.
    /// </summary>
    public class NeoPartialLeafValueConverter : JsonConverter
    {
        public override bool CanConvert(Type objectType)
        {
            return objectType == typeof(NeoPartialLeafValue);
        }

        public override bool CanWrite => true;

        public override object? ReadJson(
            JsonReader reader,
            Type objectType,
            object? existingValue,
            JsonSerializer serializer)
        {
            if (reader.TokenType == JsonToken.Null)
                return null;
            if (reader.TokenType != JsonToken.StartObject)
            {
                throw new JsonSerializationException(
                    "Partial structured-leaf value must be an object with exactly one "
                    + $"'{NeoPartialLeafValue.EnvelopeKey}' key.");
            }
            return NeoPartialLeafValue.FromEnvelope(NeoJsonObjectReader.Read(reader));
        }

        public override void WriteJson(
            JsonWriter writer,
            object? value,
            JsonSerializer serializer)
        {
            if (value is not NeoPartialLeafValue partial)
            {
                writer.WriteNull();
                return;
            }
            partial.WriteEnvelope(writer);
        }
    }

    /// <summary>
    /// Two-mode dispatch converter for <see cref="MemberValueBase"/>.
    ///
    /// <para><b>Context-aware (TValue) dispatch</b> when the field is
    /// the typed intermediate <see cref="MemberValueBase{TValue}"/>
    /// — typically <see cref="Member{TValue}.defaultValue"/>. The
    /// converter resolves the concrete subclass from the closed generic
    /// parameter (e.g. <c>MemberValueBase&lt;bool?&gt;</c> →
    /// <see cref="BoolMemberValueBase"/>), independent of the wire's
    /// <c>value</c> shape. This means a typed
    /// <see cref="StringMember.defaultValue"/> with wire
    /// <c>{"value": null}</c> produces a
    /// <see cref="StringMemberValueBase"/> with <c>value = null</c>
    /// — not a <see cref="NullMemberValueBase"/> — preserving the
    /// typed identity even when the payload is missing.</para>
    ///
    /// <para><b>Shape dispatch</b> when the field is the non-generic
    /// <see cref="MemberValueBase"/> (or <see cref="MemberValue"/>
    /// for the stored-row converter). The wire <c>value</c> token's
    /// JSON shape selects the concrete; null routes to the Null*
    /// concrete. This is the only available signal when no typing
    /// context flows from the field.</para>
    ///
    /// <para>Read-only — default Newtonsoft serialization handles
    /// writes.</para>
    /// </summary>
    public class MemberValueBaseConverter : JsonConverter
    {
        public override bool CanConvert(Type objectType)
        {
            // Anchor on MemberValueBase but explicitly NOT on the
            // MemberValue subhierarchy. MemberValue inherits from
            // MemberValueBase, so without this guard Newtonsoft would
            // route stored-row instances through this converter and lose
            // their id/timestamps. The MemberValueConverter declared
            // on MemberValue takes precedence for those.
            if (typeof(MemberValue).IsAssignableFrom(objectType))
                return false;
            return typeof(MemberValueBase).IsAssignableFrom(objectType);
        }

        public override bool CanWrite => false;

        public override object? ReadJson(
            JsonReader reader,
            Type objectType,
            object? existingValue,
            JsonSerializer serializer)
        {
            if (reader.TokenType == JsonToken.Null)
                return null;
            var obj = NeoJsonObjectReader.ReadForPopulate(reader);
            // P42 decision D10 — a MemberValueBase is only ever a
            // Member.defaultValue, which is never an animation override
            // graph, so a `~partial` envelope here is invalid wherever it
            // came from. Raised before dispatch: the context path would
            // otherwise force-feed the envelope into the declared kind's
            // payload (a Sprite default silently becoming a SpriteValue with
            // a null fileId), and the shape path would need a carrier type
            // that exists only to fail.
            PartialLeafPositionGuard.RejectDefaultCarrier(
                obj,
                "A member declaration default");
            // P76 §5 — same position rule, same reason: a declaration default
            // owns no value row, so nothing can be packed into it.
            PackedValuePositionGuard.RejectDefaultCarrier(
                obj,
                "A member declaration default");
            InitializerVariantGuard.RejectConflictingVariant(
                obj,
                "A member declaration default");
            ValueTypeGuard.Validate(obj, "A member declaration default");
            var instance = TypedHierarchyMap.Create(objectType)
                ?? ResolveByShape(obj["value"]);
            // Newtonsoft's own string parse would drop -0's sign.
            if (instance is NumberMemberValueBase && obj["value"] is JToken number)
                ValueTypeGuard.DecodeBoxedFloat(obj, number);
            // Use Populate (not ToObject) to avoid converter recursion.
            // Same trick as DiscriminatedConverter — see its docstring.
            NeoJsonObjectReader.Populate(reader, obj, serializer, instance);
            return instance;
        }

        public override void WriteJson(
            JsonWriter writer,
            object? value,
            JsonSerializer serializer)
        {
            throw new NotImplementedException(
                "MemberValueBaseConverter is read-only; default serialization handles writes.");
        }

        private static MemberValueBase ResolveByShape(JToken? token)
        {
            if (token == null)
                return new NullMemberValueBase();
            switch (token.Type)
            {
                case JTokenType.Null:
                case JTokenType.Undefined:
                    return new NullMemberValueBase();
                case JTokenType.Boolean:
                    return new BoolMemberValueBase();
                case JTokenType.Integer:
                case JTokenType.Float:
                    return new NumberMemberValueBase();
                case JTokenType.String:
                    return new StringMemberValueBase();
                case JTokenType.Array:
                    return new ArrayMemberValueBase();
                case JTokenType.Object:
                    // P42: an envelope never reaches here — ReadJson rejects
                    // it above, because this is a declaration-default
                    // position (decision D10). The negative envelope guard on
                    // each probe below still matters: it keeps a
                    // {"~partial":{"fileId":"…"}} from being mistaken for a
                    // whole File value should any other caller reuse them.
                    if (NeoDelegateValueConverter.LooksLikeValue(token))
                        return new DelegateMemberValueBase();
                    if (NeoActionValueConverter.LooksLikeValue(token))
                        return new ActionMemberValueBase();
                    if (NeoVector3ValueConverter.LooksLikeVector3Value(token))
                        return new Vector3MemberValueBase();
                    if (NeoVector2ValueConverter.LooksLikeVector2Value(token))
                        return new Vector2MemberValueBase();
                    if (NeoColorValueConverter.LooksLikeColorValue(token))
                        return new ColorMemberValueBase();
                    if (LooksLikeVariantRefValue(token))
                        return new VariantMemberValueBase();
                    if (LooksLikeSpriteValue(token))
                        return new SpriteMemberValueBase();
                    if (LooksLikeFileValue(token))
                        return new FileMemberValueBase();
                    if (LooksLikePayload(token))
                        return new PayloadMemberValueBase();
                    return new ObjectMemberValueBase();
                default:
                    return new NullMemberValueBase();
            }
        }

        /// <summary>
        /// P127 §12.1. An object payload with a field that is neither a
        /// string nor null, which no Class or Dictionary body holds.
        /// </summary>
        internal static bool LooksLikePayload(JToken token)
        {
            foreach (JProperty property in ((JObject)token).Properties())
            {
                if (property.Value.Type != JTokenType.String && property.Value.Type != JTokenType.Null)
                    return true;
            }
            return false;
        }

        private static bool LooksLikeFileValue(JToken token)
        {
            if (token.Type != JTokenType.Object)
                return false;
            // P42: an envelope is never a whole File/Sprite value, even if a
            // future envelope grew a sibling key.
            if (NeoPartialLeafValue.IsEnvelope(token))
                return false;
            return token["fileId"]?.Type == JTokenType.String;
        }

        /// <summary>
        /// P67 §6. A variant reference is exactly `classId` plus `variantId`,
        /// and `variantId` is either a string or an explicit null — which is
        /// what tells it apart from a placement sidecar that also carries a
        /// `variantId`. Exact-keyed for the same reason every other shape
        /// probe is: this decides how the row is deserialized.
        ///
        /// <para>Residual collision, unavoidable at this seam: a Dictionary
        /// member whose stored map is exactly two entries keyed `classId` and
        /// `variantId` is structurally identical to a variant reference and
        /// deserializes as one. This resolver runs on the JSON path, where the
        /// row arrives keyed by id in `values` with no member in hand, so there
        /// is nothing to discriminate on but shape - the same bound the sprite
        /// and file probes sit inside. Discriminating by member kind would mean
        /// threading the declaring member into row deserialization, a change to
        /// the export reader's contract rather than to this probe.</para>
        /// </summary>
        private static bool LooksLikeVariantRefValue(JToken token)
        {
            if (token.Type != JTokenType.Object)
                return false;
            var record = (JObject)token;
            if (record.Count != 2 && record.Count != 3)
                return false;
            if (record.Count == 3
                && record["rowValueId"]?.Type is not (JTokenType.String or JTokenType.Null))
                return false;
            JToken? classId = record["classId"];
            if (classId is null || classId.Type != JTokenType.String)
                return false;
            JToken? variantId = record["variantId"];
            if (variantId is null)
                return false;
            return variantId.Type == JTokenType.String ||
                variantId.Type == JTokenType.Null;
        }

        private static bool LooksLikeSpriteValue(JToken token)
        {
            return LooksLikeFileValue(token) &&
                token["sliceIndex"] != null &&
                (token["sliceIndex"]!.Type == JTokenType.Integer ||
                    token["sliceIndex"]!.Type == JTokenType.Float);
        }
    }

    // -------------------------------------------------------------------------
    // MemberValue — stored row (entries in the `values` map).
    // Mirrors TS-side IMemberValue (= IMemberValueProps + IWithMongoId).
    // -------------------------------------------------------------------------

    /// <summary>
    /// Non-generic base for <see cref="MemberValue{TValue}"/>. Inherits
    /// the classId from <see cref="MemberValueBase"/>; adds the
    /// stored-row metadata (id, _id, projectId, timestamps) — all required.
    /// </summary>
    [JsonConverter(typeof(MemberValueConverter))]
    public abstract class MemberValue : MemberValueBase
    {
        [JsonIgnore]
        internal NeoChangeListenerMap? copiedChangeListeners
        {
            get => metadata?.copiedChangeListeners;
            set
            {
                if (value != null || metadata != null)
                    WritableMetadata().copiedChangeListeners = value;
            }
        }

        [JsonIgnore]
        internal bool copiedListenersAdopted;

        // The caller either moves the payload or replaces it in full. Only
        // the row changes. Mutable listener state must still be isolated.
        internal MemberValue CopySharingPayload() =>
            changeListeners is null && changeListenerEndpoints is null && copiedChangeListeners is null
                && comparer is null && this is not ObjectMemberValue { inlineFields: not null } && this is not (ActionMemberValue or PartialLeafMemberValue or PayloadMemberValue)
                ? (MemberValue)CopyRow()
                : NeoClient.CloneValueRow(this);

        public string id { get; set; } = null!;
        public NeoTimestamp createdAt
        {
            get; set;
        }
        public NeoTimestamp updatedAt
        {
            get; set;
        }

        /// <summary>
        /// P61 §3 / §5.1 — evaluated arguments used to create a class
        /// instance, keyed by constructor parameter id.
        /// These are creation data, not executable source: literals remain
        /// literals, a constructed argument is the id of its materialized row,
        /// and an NSDelegate argument retains its ordinary delegate-value
        /// object. The row's <c>value</c> remains authoritative for every
        /// P75 replays these arguments to resolve omitted instance rows.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Dictionary<string, JToken?>? constructorArgs
        {
            get
            {
                if (sharedArguments)
                {
                    arguments = NeoClient.CopyConstructorArgs(arguments!, sharesTokens: false);
                    sharedArguments = false;
                }
                return arguments;
            }
            set
            {
                arguments = value;
                sharedArguments = false;
            }
        }

        private Dictionary<string, JToken?>? arguments;
        private protected bool sharedArguments;
        private string? storedInstanceConstructorId;

        /// <summary>
        /// P75 creation provenance. A string names the exact declared
        /// constructor; null selects the implicit new(). A row that names no
        /// construction at all omits this field and constructorArgs together
        /// — the two travel as one set, and a row carrying arguments without
        /// this key names a construction no reader will replay.
        /// </summary>


        /// <summary>
        /// Whether <see cref="instanceConstructorId"/> is PRESENT on this row,
        /// which is not the same question as whether it is null.
        ///
        /// <para>The field has three states, and P75 root eligibility depends
        /// on telling them apart:</para>
        /// <list type="bullet">
        ///   <item><description><b>absent</b> — this property is
        ///   <c>false</c>. The row names no construction and is therefore not
        ///   a sparse instance root, whatever <c>constructorArgs</c> holds.
        ///   </description></item>
        ///   <item><description><b>explicit null</b> — this property is
        ///   <c>true</c> and <see cref="instanceConstructorId"/> is
        ///   <c>null</c>. The row was created by the implicit
        ///   <c>new()</c>; this is the canonical stamp, paired with
        ///   <see cref="constructorArgs"/> of <c>{}</c>.</description></item>
        ///   <item><description><b>named</b> — a declared overload's id.
        ///   </description></item>
        /// </list>
        ///
        /// <para>Assigning <see cref="instanceConstructorId"/> at all — even
        /// <c>null</c> — sets this to <c>true</c>, which is what makes the
        /// explicit null survive a serialization round trip.</para>
        /// </summary>
        [JsonIgnore]
        public bool hasInstanceConstructorId
        {
            get; private set;
        }

        /// <summary>
        /// P75 creation provenance: the declared constructor that produced
        /// this instance, or <c>null</c> for the implicit <c>new()</c>. Every
        /// writer stamps it beside <c>constructorArgs</c> — see
        /// <see cref="hasInstanceConstructorId"/> for the absent-vs-explicit-
        /// null distinction, which callers must respect rather than testing
        /// this property against <c>null</c>.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Include)]
        public string? instanceConstructorId
        {
            get => storedInstanceConstructorId;
            set
            {
                storedInstanceConstructorId = value;
                hasInstanceConstructorId = true;
            }
        }

        /// <summary>
        /// Newtonsoft's conditional-serialization hook for
        /// <see cref="instanceConstructorId"/>, which is how an explicit null
        /// serializes while an absent field stays absent. It must keep this
        /// exact name and public accessibility for the serializer to find it;
        /// it is not part of the API surface and should not be called.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public bool ShouldSerializeinstanceConstructorId() =>
            hasInstanceConstructorId;

        /// <summary>P75 variant whose <c>Initialize()</c> built this instance.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? instanceVariantId
        {
            get => metadata?.instanceVariantId;
            set
            {
                if (value != null || metadata != null)
                    WritableMetadata().instanceVariantId = value;
            }
        }

        /// <summary>P68 lookup row supplied to a lookup-bound variant.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? instanceVariantRowValueId
        {
            get => metadata?.instanceVariantRowValueId;
            set
            {
                if (value != null || metadata != null)
                    WritableMetadata().instanceVariantRowValueId = value;
            }
        }

        /// <summary>
        /// True once <see cref="instanceAppliedVariantId"/> was assigned, even
        /// to <c>null</c>. Base writes an explicit null so a sparse save entry
        /// retires an authored layer instead of inheriting it.
        /// </summary>
        [JsonIgnore]
        public bool hasInstanceAppliedVariant
        {
            get; private set;
        }

        /// <summary>
        /// P75 §6 variant <c>ToVariant</c> last applied to this instance. Its
        /// Overrides and ChildOverrides layer over the construction; its Apply
        /// writes are ordinary overrides.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Include)]
        public string? instanceAppliedVariantId
        {
            get => metadata?.appliedVariantId;
            set
            {
                if (value != null || metadata != null)
                    WritableMetadata().appliedVariantId = value;
                hasInstanceAppliedVariant = true;
            }
        }

        /// <summary>P68 lookup row of the applied variant.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Include)]
        public string? instanceAppliedVariantRowValueId
        {
            get => metadata?.instanceAppliedVariantRowValueId;
            set
            {
                if (value != null || metadata != null)
                    WritableMetadata().instanceAppliedVariantRowValueId = value;
            }
        }

        /// <summary>
        /// Newtonsoft's conditional-serialization hook for
        /// <see cref="instanceAppliedVariantId"/>. Not part of the API surface.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public bool ShouldSerializeinstanceAppliedVariantId() =>
            hasInstanceAppliedVariant;

        /// <summary>
        /// Newtonsoft's conditional-serialization hook for
        /// <see cref="instanceAppliedVariantRowValueId"/>. Not part of the API
        /// surface.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public bool ShouldSerializeinstanceAppliedVariantRowValueId() =>
            hasInstanceAppliedVariant;

        /// <summary>
        /// The <see cref="containerId"/> of an authored entry that a script
        /// removed while a constructor argument still holds it.
        /// </summary>
        internal const string NoContainer = "";

        /// <summary>
        /// Set iff this row is an entry of an <b>unordered</b> List value
        /// (<see cref="ListMember.ListKind"/> ==
        /// <see cref="NeoListKind.Unordered"/>): the list
        /// VALUE id the row belongs to. Stamped at creation and immutable
        /// thereafter — membership of an unordered list is the set of live
        /// rows carrying its id here; the list value itself stores only the
        /// null-vs-present discriminator (<c>null</c> or <c>[]</c>). A saved
        /// row without it keeps its authored membership;
        /// <see cref="NoContainer"/> ends that.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? containerId
        {
            get; set;
        }

        /// <summary>
        /// Storage partition stamp (specs/list-member-and-tilegrid-scaling.md
        /// §6): the partition this row is serialized/loaded/committed with.
        /// Absent (<c>null</c>) means the "main" partition. Stamped at creation
        /// and immutable thereafter; world grids stamp their <c>Children</c>
        /// placement subtree with <c>world:&lt;gridClassId&gt;</c> (the grid root
        /// and its light metadata stay in main). Purely a lifecycle/serialization
        /// concern — the in-memory value graph stays one dictionary per
        /// ownership regardless of partition.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? mapKey
        {
            get; set;
        }

        /// <summary>
        /// Stable identity of the authored value row from which this
        /// instance-owned row was materialized. Object placements use this
        /// provenance to address authored Children entries exactly after
        /// each placement receives fresh value ids. It is immutable across
        /// Save/Session shadows and is never inferred from a name or list
        /// position.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? sourceValueId
        {
            get; set;
        }

        /// <summary>
        /// Generic-bindings stamp (specs/class-generics.md
        /// Decision 9): present on value rows whose member subtree
        /// references generic params — the exact closed type each
        /// referenced param binds. Stamped at creation from the enclosing
        /// context's environment and immutable thereafter, the same
        /// creation-time-immutable row context as
        /// <see cref="containerId"/>/<see cref="mapKey"/>.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        [JsonConverter(typeof(GenericBindingsStampConverter))]
        public Dictionary<string, TypeBinding>? genericBindings
        {
            get => metadata?.genericBindings;
            set
            {
                if (value != null || metadata != null)
                    WritableMetadata().genericBindings = value;
            }
        }

        /// <summary>
        /// Save-overlay tombstone marker. When set to
        /// <see cref="NeoValueMarks.Removed"/>, this row represents an
        /// <b>explicitly removed/emptied</b> optional value and resolves as
        /// unset/null — distinct from the row being absent (which falls through
        /// to the authored default). Null for ordinary values. Only meaningful in
        /// the Save/Session overlay stores; authored asset rows never carry it.
        /// </summary>
        public string? mark
        {
            get; set;
        }

        /// <summary>True when this row is a removal tombstone.</summary>
        // Most rows carry no mark; the null test spares them a string compare.
        public bool IsRemoved => mark is not null && mark == NeoValueMarks.Removed;
    }

    /// <summary>Well-known values for <see cref="MemberValue.mark"/>.</summary>
    public static class NeoValueMarks
    {
        /// <summary>An optional value that the save explicitly emptied (resolves as unset, not default).</summary>
        public const string Removed = "removed";
    }

    /// <summary>
    /// Typed stored-row intermediate. Concrete shapes extend this with
    /// the already-nullable <typeparamref name="TValue"/> — e.g.
    /// <c>NumberMemberValue : MemberValue&lt;double?&gt;</c>.
    /// Implements <see cref="IMemberValueBase{TValue}"/> in parallel
    /// with <see cref="MemberValueBase{TValue}"/>, so a
    /// <c>NumberMemberValue</c> and <c>NumberMemberValueBase</c>
    /// share a common interface for typed value access.
    /// </summary>
    public abstract class MemberValue<TValue>
        : MemberValue, IMemberValueBase<TValue>
    {
        public virtual TValue? value { get; set; } = default!;
    }

    /// <summary>
    /// Stored value for a Null / NSProperty member. Typed
    /// <c>object?</c> in parallel with
    /// <see cref="NullMemberValueBase"/>.
    /// </summary>
    public sealed class NullMemberValue : MemberValue<object?>
    {
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        internal NeoTileSaveLocation? tileEdit;
    }

    /// <summary>Stored value for a Bool member.</summary>
    public sealed class BoolMemberValue : MemberValue<bool?>
    {
    }

    /// <summary>Stored value for an Int / Float member.</summary>
    public sealed class NumberMemberValue : MemberValue<double?>
    {
        /// <summary>
        /// Writes through the stored float codec, so NaN, the infinities and
        /// <c>-0</c> write as their symbol strings (P127 §12.1). An int never
        /// holds one.
        /// </summary>
        [JsonConverter(typeof(NeoStoredNumberJsonConverter))]
        public new double? value
        {
            get => base.value;
            set => base.value = value;
        }

        // The row owns its box, so replacing/reclaiming a row also releases it.
        // Check the value because importers and tests can edit DTOs in place.
        private object? cachedNumber;
        [JsonIgnore]
        internal object? BoxedValue
        {
            get
            {
                if (!value.HasValue)
                    return cachedNumber = null;
                if (cachedNumber is double previous && System.BitConverter.DoubleToInt64Bits(previous) == System.BitConverter.DoubleToInt64Bits(value.Value))
                    return cachedNumber;
                // A small whole number reads as its shared box, so a row
                // written with a new count reads back without allocating.
                return cachedNumber = NeoNumbers.Box(value.Value);
            }
        }
    }

    /// <summary>Stored value for a String member.</summary>
    public sealed class StringMemberValue : MemberValue<string?>
    {
        public NeoStringLocalizationMode? neoLocalizationMode;
    }

    /// <summary>Stored value for a List / Enum / Lookup member.</summary>
    public sealed class ArrayMemberValue : MemberValue<string[]?>
    {
    }

    /// <summary>Stored value for a Dictionary / Class member.</summary>
    public sealed class ObjectMemberValue : MemberValue<Dictionary<string, string>?>
    {
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        internal NeoTileSaveLocation? tileEdit;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public int[]? tileSize;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public double? tilePlacedAt;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        internal NeoTileState? tileState;
        [JsonIgnore] internal NeoTilePlacementRecord? tileView;

        // A private placement can keep one edge inline. Its dictionary
        // belongs to the row and is built only if a map consumer asks for it.
        [JsonIgnore]
        internal Dictionary<string, string>? Materialized
        {
            get
            {
                if (tileView?.PendingCell is { } owner)
                    owner.OpenTileCell(this, tileView);
                if (base.value == null && inlineFields != null)
                {
                    base.value = new();
                    if (inlineFields.childId is { } child)
                    {
                        base.value.Add(inlineFields.childKey!, child);
                        inlineFields.childKey = inlineFields.childId = null;
                    }
                }
                return base.value;
            }
        }

        [JsonIgnore] internal bool HasPayload => base.value != null || inlineFields != null || tileView?.PendingCell != null;
        [JsonIgnore] internal bool HasMaterializedMap => base.value != null;
        [JsonIgnore] internal int StoredCount => base.value?.Count ?? (inlineFields?.childId == null && tileView?.PendingCell == null ? 0 : 1);

        // Ownership and indexing walk only children that already exist.
        // Enumeration must not give an unopened default a row or an id.
        internal struct StoredFields
        {
            private Dictionary<string, string>.Enumerator fields;
            private readonly KeyValuePair<string, string> single;
            private bool consumed;

            internal StoredFields(ObjectMemberValue row, bool expand = false)
            {
                this = default;
                if (expand)
                    row.inlineFields?.client.MaterializePrivate(row);
                if (row.inlineFields?.childId is { } child)
                    single = new(row.inlineFields.childKey!, child);
                else if (row.StoredCount != 0)
                    fields = row.Materialized!.GetEnumerator();
                else
                    consumed = true;
            }

            public readonly StoredFields GetEnumerator() => this;
            public readonly KeyValuePair<string, string> Current => single.Key != null ? single : fields.Current;

            public bool MoveNext()
            {
                if (consumed)
                    return false;
                if (single.Key == null)
                    return fields.MoveNext();
                consumed = true;
                return true;
            }
        }

        internal bool StoresChild(string id) =>
            (tileView != null ? Materialized : base.value)?.ContainsValue(id) ?? (inlineFields?.childId == id);

        internal bool HasField(string key)
        {
            if (tileView?.PendingCell != null && key == "Cell")
                return true;
            if (base.value?.ContainsKey(key) == true)
                return true;
            if (inlineFields?.clone is { } clone)
            {
                foreach (var field in clone.Fields)
                    if (field.key == key)
                        return true;
                return false;
            }
            return inlineFields?.layout.offsets.ContainsKey(key) == true;
        }

        internal string? StoredFieldId(string key, bool expand = true)
        {
            if (key == "Cell" && tileView?.PendingCell is { } owner)
                owner.OpenTileCell(this, tileView);
            string? id = null;
            if (base.value != null)
                base.value.TryGetValue(key, out id);
            else if (inlineFields?.childKey == key)
                id = inlineFields.childId;
            if (id == null && expand && inlineFields != null)
            {
                inlineFields.client.MaterializePrivate(this, key);
                return StoredFieldId(key, expand: false);
            }
            return id;
        }

        public override Dictionary<string, string>? value
        {
            get
            {
                inlineFields?.client.MaterializePrivate(this);
                return Materialized;
            }
            set => base.value = value;
        }
        [JsonIgnore] internal NeoGeneratedTypesSupport.InlinePlacement? inlineFields;

        // Called only on a private template with no stored children. Its tokens
        // never escape: each instance takes a deep copy on first access.
        internal ObjectMemberValue Instantiate(string instanceId)
        {
            var row = (ObjectMemberValue)CopyRow();
            row.id = instanceId;
            row.value = null;
            row.sharedArguments = constructorArgs is not null;
            return row;
        }

        /// <summary>
        /// This row reading <paramref name="fields"/> in place of its own.
        /// The view shares everything else the row carries, so it is read
        /// only.
        /// </summary>
        internal ObjectMemberValue ReadOnlyViewOver(Dictionary<string, string> fields)
        {
            inlineFields?.client.MaterializePrivate(this);
            var view = (ObjectMemberValue)CopyRow();
            view.value = fields;
            return view;
        }

        // Membership is independent of the object's fields and constructor inputs.
        // As with ReadOnlyViewOver, never mutate the shared payload.
        internal ObjectMemberValue WithContainer(string? id)
        {
            inlineFields?.client.MaterializePrivate(this);
            var row = (ObjectMemberValue)CopyRow();
            row.containerId = id;
            return row;
        }
    }

    /// <summary>
    /// P127 §12.1. Stored value whose object payload holds non-string
    /// fields: a <c>CultureInfo</c>, <c>NumberFormatInfo</c> or
    /// <c>BuiltInComparer</c> payload. Class and Dictionary bodies map keys to
    /// row ids, so a field of any other JSON type tells the two apart. Kept as
    /// raw JSON for the evaluator to reload.
    /// </summary>
    public sealed class PayloadMemberValue : MemberValue<JObject?>, IMemberValueBase<JObject?>
    {
        /// <summary>
        /// The <c>CultureInfo</c> or <c>NumberFormatInfo</c> this row reads
        /// as, or was written from. Writes to it persist through the slot
        /// (P127 §12.1), so <see cref="value"/> is its current payload, or
        /// its last stored payload while retained NativeDigits has an invalid length.
        /// </summary>
        [JsonIgnore]
        internal object? live;

        public new JObject? value
        {
            get => live is null ? base.value : NeoStorablePayloads.TryEncode(live) ?? base.value;
            set => base.value = value;
        }

        /// <summary>The payload this row was stored with, before C#'s writes to <see cref="live"/>.</summary>
        internal JObject? storedValue => base.value;
    }

    /// <summary>Stored value for an NSDelegate member.</summary>
    public sealed class DelegateMemberValue : MemberValue<NeoDelegateValue?>
    {
    }

    /// <summary>
    /// Stored value for an NSAction member — the live listener set that
    /// <c>+=</c> / <c>-=</c> write through (P62 §3.3).
    /// </summary>
    public sealed class ActionMemberValue : MemberValue<NeoActionValue?>
    {
    }

    /// <summary>Stored value for an Audio file member.</summary>
    public sealed class FileMemberValue : MemberValue<FileValue?>
    {
    }

    /// <summary>Stored value for a Sprite member.</summary>
    public sealed class SpriteMemberValue : MemberValue<SpriteValue?>
    {
    }

    /// <summary>Stored value for a Variant member (P67 §6).</summary>
    public sealed class VariantMemberValue : MemberValue<VariantRefValue?>
    {
    }

    /// <summary>Stored value for a Vector2 / Vector2Int member.</summary>
    public sealed class Vector2MemberValue : MemberValue<NeoVector2Value?>
    {
    }

    /// <summary>Stored value for a Vector3 / Vector3Int member.</summary>
    public sealed class Vector3MemberValue : MemberValue<NeoVector3Value?>
    {
    }

    /// <summary>Stored value for a Color member.</summary>
    public sealed class ColorMemberValue : MemberValue<NeoColorValue?>
    {
    }

    /// <summary>
    /// Stored row holding a <b>partial</b> structured-leaf value — the P42
    /// <c>~partial</c> envelope (decision D1). Legal only for a structured
    /// leaf (Sprite / Vector2(Int) / Vector3(Int) / Color) inside an
    /// animation override graph; everywhere else it is invalid data and the
    /// kind-aware consumer must say so by name.
    ///
    /// <para>Because <c>NeoMember.Create</c> picks the node CLR type from the
    /// member <i>declaration</i> kind, a row of this type never satisfies the
    /// <c>TValue</c> of the node it lands under (a <c>NeoMemberSprite</c>
    /// wants <see cref="SpriteMemberValue"/>) — so it resolves as null
    /// through the typed accessor and is reached instead via
    /// <c>NeoMember.partialLeafValue</c>, which is untyped by construction
    /// and therefore cannot fail a cast.</para>
    /// </summary>
    public sealed class PartialLeafMemberValue : MemberValue<NeoPartialLeafValue?>
    {
    }

    /// <summary>
    /// Two-mode dispatch converter for <see cref="MemberValue"/>.
    /// Same dual logic as <see cref="MemberValueBaseConverter"/>,
    /// scoped to the stored-row hierarchy: TValue dispatch when the
    /// field is the typed intermediate <see cref="MemberValue{TValue}"/>;
    /// shape dispatch when the field is the non-generic
    /// <see cref="MemberValue"/> (e.g., as the value type of the
    /// <c>values</c> map). Read-only — default Newtonsoft serialization
    /// handles writes.
    /// </summary>
    public class MemberValueConverter : JsonConverter
    {
        public override bool CanConvert(Type objectType) =>
            typeof(MemberValue).IsAssignableFrom(objectType);

        public override bool CanWrite => false;

        public override object? ReadJson(
            JsonReader reader,
            Type objectType,
            object? existingValue,
            JsonSerializer serializer)
        {
            if (reader.TokenType == JsonToken.Null)
                return null;
            var obj = NeoJsonObjectReader.ReadForPopulate(reader);
            // P76 §5 — every row set expands once, where it is assembled
            // (ProjectDataConverter). By the time a row reaches here it is
            // logical, so a surviving envelope means the expansion boundary was
            // bypassed. See PackedValuePositionGuard for why this must fail
            // rather than fall through to shape dispatch.
            PackedValuePositionGuard.RejectUnexpanded(obj, "A member value row");
            InitializerVariantGuard.RejectConflictingVariant(
                obj,
                "A member value row");
            ConstructorArgsGuard.Validate(obj, "A member value row");
            ValueTypeGuard.Validate(obj, "A member value row");
            var instance = TypedHierarchyMap.Create(objectType)
                ?? ResolveByShape(obj["value"]);
            NeoJsonObjectReader.Populate(reader, obj, serializer, instance);
            return instance;
        }

        public override void WriteJson(
            JsonWriter writer,
            object? value,
            JsonSerializer serializer)
        {
            throw new NotImplementedException(
                "MemberValueConverter is read-only; default serialization handles writes.");
        }

        private static MemberValue ResolveByShape(JToken? token)
        {
            if (token == null)
                return new NullMemberValue();
            switch (token.Type)
            {
                case JTokenType.Null:
                case JTokenType.Undefined:
                    return new NullMemberValue();
                case JTokenType.Boolean:
                    return new BoolMemberValue();
                case JTokenType.Integer:
                case JTokenType.Float:
                    return new NumberMemberValue();
                case JTokenType.String:
                    return new StringMemberValue();
                case JTokenType.Array:
                    return new ArrayMemberValue();
                case JTokenType.Object:
                    // P42: the `~partial` envelope probe MUST come first —
                    // see MemberValueBaseConverter.ResolveByShape.
                    //
                    // P76 has no matching arm on purpose. A `~packed` envelope
                    // is a CHILD occupying a position inside this row's body,
                    // never this row's own value, so there is no packed row
                    // type to resolve to. ReadJson rejects one by name above.
                    if (NeoPartialLeafValue.IsEnvelope(token))
                        return new PartialLeafMemberValue();
                    if (NeoDelegateValueConverter.LooksLikeValue(token))
                        return new DelegateMemberValue();
                    if (NeoActionValueConverter.LooksLikeValue(token))
                        return new ActionMemberValue();
                    if (NeoVector3ValueConverter.LooksLikeVector3Value(token))
                        return new Vector3MemberValue();
                    if (NeoVector2ValueConverter.LooksLikeVector2Value(token))
                        return new Vector2MemberValue();
                    if (NeoColorValueConverter.LooksLikeColorValue(token))
                        return new ColorMemberValue();
                    if (LooksLikeVariantRefValue(token))
                        return new VariantMemberValue();
                    if (LooksLikeSpriteValue(token))
                        return new SpriteMemberValue();
                    if (LooksLikeFileValue(token))
                        return new FileMemberValue();
                    if (MemberValueBaseConverter.LooksLikePayload(token))
                        return new PayloadMemberValue();
                    return new ObjectMemberValue();
                default:
                    return new NullMemberValue();
            }
        }

        private static bool LooksLikeFileValue(JToken token)
        {
            if (token.Type != JTokenType.Object)
                return false;
            // P42: see MemberValueBaseConverter.LooksLikeFileValue.
            if (NeoPartialLeafValue.IsEnvelope(token))
                return false;
            return token["fileId"]?.Type == JTokenType.String;
        }

        /// <summary>
        /// P67 §6. A variant reference is exactly `classId` plus `variantId`,
        /// and `variantId` is either a string or an explicit null — which is
        /// what tells it apart from a placement sidecar that also carries a
        /// `variantId`. Exact-keyed for the same reason every other shape
        /// probe is: this decides how the row is deserialized.
        ///
        /// <para>Residual collision, unavoidable at this seam: a Dictionary
        /// member whose stored map is exactly two entries keyed `classId` and
        /// `variantId` is structurally identical to a variant reference and
        /// deserializes as one. This resolver runs on the JSON path, where the
        /// row arrives keyed by id in `values` with no member in hand, so there
        /// is nothing to discriminate on but shape - the same bound the sprite
        /// and file probes sit inside. Discriminating by member kind would mean
        /// threading the declaring member into row deserialization, a change to
        /// the export reader's contract rather than to this probe.</para>
        /// </summary>
        private static bool LooksLikeVariantRefValue(JToken token)
        {
            if (token.Type != JTokenType.Object)
                return false;
            var record = (JObject)token;
            if (record.Count != 2 && record.Count != 3)
                return false;
            if (record.Count == 3
                && record["rowValueId"]?.Type is not (JTokenType.String or JTokenType.Null))
                return false;
            JToken? classId = record["classId"];
            if (classId is null || classId.Type != JTokenType.String)
                return false;
            JToken? variantId = record["variantId"];
            if (variantId is null)
                return false;
            return variantId.Type == JTokenType.String ||
                variantId.Type == JTokenType.Null;
        }

        private static bool LooksLikeSpriteValue(JToken token)
        {
            return LooksLikeFileValue(token) &&
                token["sliceIndex"] != null &&
                (token["sliceIndex"]!.Type == JTokenType.Integer ||
                    token["sliceIndex"]!.Type == JTokenType.Float);
        }
    }

    // A typed declaration selects its carrier even when the wire value is null.
    internal static class TypedHierarchyMap
    {
        private static readonly Dictionary<Type, Func<MemberValueBase>> factories = new()
        {
            [typeof(MemberValueBase<object>)] = static () => new NullMemberValueBase(),
            [typeof(MemberValueBase<bool?>)] = static () => new BoolMemberValueBase(),
            [typeof(MemberValueBase<double?>)] = static () => new NumberMemberValueBase(),
            [typeof(MemberValueBase<string>)] = static () => new StringMemberValueBase(),
            [typeof(MemberValueBase<string[]>)] = static () => new ArrayMemberValueBase(),
            [typeof(MemberValueBase<Dictionary<string, string>>)] = static () => new ObjectMemberValueBase(),
            [typeof(MemberValueBase<NeoDelegateValue?>)] = static () => new DelegateMemberValueBase(),
            [typeof(MemberValueBase<NeoActionValue?>)] = static () => new ActionMemberValueBase(),
            [typeof(MemberValueBase<FileValue?>)] = static () => new FileMemberValueBase(),
            [typeof(MemberValueBase<SpriteValue?>)] = static () => new SpriteMemberValueBase(),
            [typeof(MemberValueBase<VariantRefValue?>)] = static () => new VariantMemberValueBase(),
            [typeof(MemberValueBase<JObject>)] = static () => new PayloadMemberValueBase(),
            [typeof(MemberValueBase<NeoVector2Value?>)] = static () => new Vector2MemberValueBase(),
            [typeof(MemberValueBase<NeoVector3Value?>)] = static () => new Vector3MemberValueBase(),
            [typeof(MemberValueBase<NeoColorValue?>)] = static () => new ColorMemberValueBase(),
            [typeof(MemberValue<object>)] = static () => new NullMemberValue(),
            [typeof(MemberValue<bool?>)] = static () => new BoolMemberValue(),
            [typeof(MemberValue<double?>)] = static () => new NumberMemberValue(),
            [typeof(MemberValue<string>)] = static () => new StringMemberValue(),
            [typeof(MemberValue<string[]>)] = static () => new ArrayMemberValue(),
            [typeof(MemberValue<Dictionary<string, string>>)] = static () => new ObjectMemberValue(),
            [typeof(MemberValue<JObject>)] = static () => new PayloadMemberValue(),
            [typeof(MemberValue<NeoDelegateValue?>)] = static () => new DelegateMemberValue(),
            [typeof(MemberValue<NeoActionValue?>)] = static () => new ActionMemberValue(),
            [typeof(MemberValue<FileValue?>)] = static () => new FileMemberValue(),
            [typeof(MemberValue<SpriteValue?>)] = static () => new SpriteMemberValue(),
            [typeof(MemberValue<VariantRefValue?>)] = static () => new VariantMemberValue(),
            [typeof(MemberValue<NeoVector2Value?>)] = static () => new Vector2MemberValue(),
            [typeof(MemberValue<NeoVector3Value?>)] = static () => new Vector3MemberValue(),
            [typeof(MemberValue<NeoColorValue?>)] = static () => new ColorMemberValue(),
            [typeof(MemberValue<NeoPartialLeafValue?>)] = static () => new PartialLeafMemberValue(),
        };

        internal static MemberValueBase? Create(Type context) =>
            factories.TryGetValue(context, out var create) ? create() : null;
    }

    /// <summary>A JSON token as the plain runtime value the evaluator reads.</summary>
    internal static class NeoJsonRuntimeValue
    {
        internal static object? From(JToken token)
        {
            if (token is JArray array)
            {
                var items = new object?[array.Count];
                for (int i = 0; i < items.Length; i++)
                    items[i] = From(array[i]);
                return items;
            }
            if (token is JObject obj)
            {
                var fields = new Dictionary<string, object?>(obj.Count);
                foreach (var property in obj.Properties())
                    fields.Add(property.Name, From(property.Value));
                return fields;
            }
            return token.Type switch
            {
                JTokenType.Boolean => token.Value<bool>(),
                JTokenType.Integer => token.Value<long>(),
                JTokenType.Float => token.Value<double>(),
                JTokenType.String => token.Value<string>(),
                JTokenType.Null or JTokenType.Undefined => null,
                _ => token.ToObject<object>(),
            };
        }
    }
}
