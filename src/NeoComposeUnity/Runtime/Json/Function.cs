// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NeoCompose.Runtime.Json
{
    /// <summary>
    /// Abstract base for the TS-side <c>TNSFunction</c> discriminated
    /// union. Collection variants include Select / First / FirstOrDefault /
    /// Where / Contains / Count / IndexOf. Newtonsoft dispatches on <see cref="type"/>
    /// via {@link FunctionConverter}.
    ///
    /// Each variant carries a per-shape <c>info</c> sub-object — see
    /// the per-subclass docs.
    /// </summary>
    [JsonConverter(typeof(FunctionConverter))]
    public abstract class Function
    {
        /// <summary>One of <see cref="FunctionKind"/>.</summary>
        public string type = null!;
    }

    // ---------- Per-info shapes ----------
    // Mirrors TS-side INSFunctionCollection*Info family.

    /// <summary>
    /// Info for the intrinsic Class.Clone operation. The exact constructed
    /// Class is carried on the wire so this never masquerades as a
    /// schema Function member.
    /// </summary>
    public class FunctionClassCloneInfo
    {
        public Pointer receiverPointer = null!;
        /// <summary>The receiver's static type: a class, or an interface (P113 §4.3).</summary>
        public TypeInfo schemaClassInfo = null!;
    }

    /// <summary>One explicitly supplied field of a Class constructor.</summary>
    public class FunctionClassConstructorField
    {
        public string schemaKey = null!;
        public string memberId = null!;
        public Pointer valuePointer = null!;
    }

    /// <summary>
    /// Constructor intrinsic payload. Argument ordering/default decisions are
    /// already compiled into <see cref="fields"/> by the shared language
    /// package; the runtime materializes only those explicit values and lets
    /// normal Class defaults fill required omissions.
    /// </summary>
    public class FunctionClassConstructorInfo : ISchemaResolutionSite
    {
        public ClassTypeInfo schemaClassInfo = null!;
        public FunctionClassConstructorField[] fields = null!;

        /// <summary>The runtime's validated metadata for this construction site.</summary>
        [JsonIgnore]
        internal NeoGeneratedTypesSupport.ResolvedSite? resolvedSite;

        void ISchemaResolutionSite.ForgetResolution()
        {
            resolvedSite = null;
            buffers = null;
        }

        [JsonIgnore]
        internal NeoGeneratedTypesSupport.ConstructionSiteBuffers? buffers;
    }

    /// <summary>
    /// P43 §6.1 — one named argument of a declared-constructor call. Unlike
    /// <see cref="FunctionClassConstructorField"/> this names a <b>parameter</b>
    /// of the resolved overload, which is not a schema key and not a member.
    /// </summary>
    public class DeclaredConstructorArgument
    {
        /// <summary>Declared parameter name on the resolved overload.</summary>
        public string name = null!;
        public Pointer valuePointer = null!;
    }

    /// <summary>
    /// P43 §6.1 payload for <c>new Foo(Named: …) { X = … }</c> against a class
    /// that declares constructors.
    /// </summary>
    public class DeclaredConstructorInfo : ISchemaResolutionSite
    {
        public ClassTypeInfo schemaClassInfo = null!;

        /// <summary>
        /// Resolved overload's constructor record id. <c>null</c> is the
        /// implicit <c>new()</c> a class keeps even after declaring
        /// constructors (§6.1.2): member initializers only, no body.
        /// </summary>
        public string? constructorId;

        public DeclaredConstructorArgument[] args = null!;

        /// <summary>
        /// Call-site initializer block, applied <b>last</b> so an explicit
        /// assignment wins over anything the body wrote (§6.1 step 4). Same
        /// shape as the <c>classConstructor</c> fields.
        /// </summary>
        public FunctionClassConstructorField[] fields = null!;

        /// <summary>The runtime's resolved constructor for this call site.</summary>
        [JsonIgnore]
        internal NeoGeneratedTypesSupport.ResolvedSite? resolvedSite;

        void ISchemaResolutionSite.ForgetResolution()
        {
            resolvedSite = null;
            buffers = null;
        }

        [JsonIgnore]
        internal NeoGeneratedTypesSupport.ConstructionSiteBuffers? buffers;
    }

    /// <summary>
    /// Info shape for <c>select</c>: collection + projection function.
    /// Mirrors TS-side <c>INSFunctionCollectionSelectInfo</c>.
    /// </summary>
    public class FunctionCollectionSelectInfo
    {
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public TypeInfo? lazyElementType;
        public Pointer collectionPointer = null!;
        public FunctionWithReturnType function = null!;
    }

    /// <summary>
    /// Info shape for <c>where</c>: collection + required Bool predicate.
    /// Mirrors TS-side <c>INSFunctionCollectionBoolInfo</c>.
    /// </summary>
    public class FunctionCollectionBoolInfo
    {
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public TypeInfo? lazyElementType;
        public Pointer collectionPointer = null!;
        public FunctionWithReturnType function = null!;
    }

    /// <summary>
    /// Info shape for <c>first</c> / <c>firstOrDefault</c>: collection +
    /// optional Bool predicate. Mirrors TS-side
    /// <c>INSFunctionCollectionOptionalBoolInfo</c>.
    /// <see cref="function"/> is <c>... | null | undefined</c> on the
    /// wire — nullable here; absent / null both mean "no predicate".
    /// </summary>
    public class FunctionCollectionOptionalBoolInfo
    {
        public Pointer collectionPointer = null!;
        public FunctionWithReturnType? function;
    }

    /// <summary>The static equality type and optional comparer, closed over the running frame.</summary>
    public sealed class EqualitySite
    {
        public TypeInfo type = null!;
        public Pointer? comparer;
    }

    /// <summary>The static ordering type and optional comparer, closed over the running frame.</summary>
    public sealed class OrderingSite
    {
        public TypeInfo type = null!;
        public Pointer? comparer;
    }

    /// <summary>
    /// Info shape for <c>contains</c>: collection + value pointer to
    /// compare against each entry. Mirrors TS-side
    /// <c>INSFunctionCollectionContainsInfo</c>.
    /// </summary>
    public class FunctionCollectionContainsInfo
    {
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public bool? keys;
        public EqualitySite? equality;
        public bool? last;
        public bool @float;
        public bool @decimal;
        public Pointer collectionPointer = null!;
        public Pointer valuePointer = null!;
        /// <summary>Entries compare by identity (see <see cref="Condition.reference"/>).</summary>
        public bool reference;
    }

    /// <summary>
    /// Info for a declared List index lookup. The schema provenance is
    /// carried in IR so runtime evaluation does not depend on generated
    /// wrapper classes.
    /// </summary>
    public class FunctionListIndexInfo
    {
        public Pointer collectionPointer = null!;
        public string listMemberId = null!;
        public string schemaKey = null!;
        public bool unique;
        /// <summary>One of <see cref="ListIndexKeyKind"/>.</summary>
        public string keyKind = null!;
        public string? keyEnumId;
        /// <summary>
        /// Present for direct keyed lookup; omitted when the declared index
        /// is evaluated as a read-only Dictionary view.
        /// </summary>
        public Pointer? keyPointer;
    }

    /// <summary>
    /// Info shape for global dialogue-memory functions
    /// (<c>VisitCount</c> / <c>HasVisited</c>): one string pointer.
    /// Mirrors TS-side <c>INSFunctionDialogueMemoryInfo</c>.
    /// </summary>
    public class FunctionDialogueMemoryInfo
    {
        public Pointer pointer = null!;
    }

    /// <summary>P105 §2.5 — what a dialogue request asks. Mirrors TS-side <c>TNSDialogueOp</c>.</summary>
    public static class DialogueOp
    {
        public const string TryTrigger = "TryTrigger";
        public const string CanTrigger = "CanTrigger";
    }

    /// <summary>
    /// Info shape for <c>dialogueGroup</c>: <c>root.Dialogues.&lt;Group&gt;</c>
    /// requests (P105 §2.5). Mirrors TS-side <c>INSFunctionDialogueGroup</c>.
    /// </summary>
    public class FunctionDialogueGroupInfo
    {
        /// <summary>One of <see cref="DialogueOp"/>.</summary>
        public string op = null!;
        public string groupId = null!;
        /// <summary>The lookup entry; present exactly for a lookup group.</summary>
        public Pointer? valuePointer;
        public Pointer[]? valuePointers;
        /// <summary><c>NeoDelegate&lt;void&gt;?</c>; only <c>TryTrigger</c> carries it.</summary>
        public Pointer? onFinishPointer;
    }

    /// <summary>
    /// Info shape for <c>dialogue</c>: <c>root.Dialogues.TryTrigger(id)</c>
    /// and the <c>NeoDialogueReference</c> methods (P105 §2.5). Mirrors
    /// TS-side <c>INSFunctionDialogue</c>.
    /// </summary>
    public class FunctionDialogueInfo
    {
        /// <summary>One of <see cref="DialogueOp"/>.</summary>
        public string op = null!;
        public Pointer dialogueIdPointer = null!;
        /// <summary><c>NeoDelegate&lt;void&gt;?</c>; only <c>TryTrigger</c> carries it.</summary>
        public Pointer? onFinishPointer;
    }

    /// <summary>
    /// Info shape for global vector constructors. Mirrors TS-side
    /// <c>INSFunctionVectorConstructorInfo</c>.
    /// </summary>
    public class FunctionVectorConstructorInfo
    {
        public MemberKind vectorType;
        public Pointer[] componentPointers = null!;
        // Evaluator cache: the components a constructor of number literals
        // built, so later evaluations reuse them. 0 until its first
        // evaluation, then 1 when cached or -1 for a constructor that reads anything else.
        internal sbyte constant;
        internal NeoScript.NSGetterEvaluator.VectorPlan? calculation;
        internal byte constantShape;
        internal double constantX, constantY, constantZ, constantW;
    }

    /// <summary>
    /// P42 §2.3. Info shape for <c>imageSlice</c> —
    /// <c>Images.&lt;Name&gt;.Slice(n)</c>. Mirrors TS-side
    /// <c>INSFunctionImageSliceInfo</c>. Modelled on
    /// <see cref="FunctionVectorConstructorInfo"/>: both build a raw
    /// structured-leaf value out of pointers, with no schema provenance.
    /// </summary>
    public class FunctionImageSliceInfo
    {
        /// <summary>
        /// Pointer to the project image <b>file record id</b>. The compiler
        /// already resolved the registry symbol against the project document,
        /// so this is a plain string on both runtimes.
        /// </summary>
        public Pointer filePointer = null!;

        /// <summary>Pointer to the int slice index.</summary>
        public Pointer sliceIndexPointer = null!;
    }

    /// <summary>
    /// Info shape for <c>stringOp</c>: a method-call-style string builtin
    /// (<c>ToLower</c>/<c>ToUpper</c>/<c>Trim</c>/<c>StartsWith</c>/
    /// <c>EndsWith</c>). Mirrors TS-side <c>INSFunctionStringOpInfo</c>.
    /// </summary>
    public class FunctionStringOpInfo
    {
        /// <summary>One of <see cref="StringOpKind"/>.</summary>
        public string op = null!;
        public Pointer receiverPointer = null!;
        /// <summary>Present for startsWith/endsWith.</summary>
        public Pointer? argPointer;
        public Pointer? replacementPointer;
    }

    /// <summary>
    /// Info shape for <c>decimalOp</c>: a method-call-style decimal builtin
    /// (specs/decimal-member.md decision 7). Mirrors TS-side
    /// <c>INSFunctionDecimalOpInfo</c>.
    /// </summary>
    public class FunctionDecimalOpInfo
    {
        /// <summary>One of <see cref="DecimalOpKind"/>.</summary>
        public string op = null!;
        /// <summary>Decimal receiver (round/divide/toFloat) or Float receiver (toDecimal).</summary>
        public Pointer receiverPointer = null!;
        /// <summary>Present for divide: the divisor (Decimal, or Int widened exactly).</summary>
        public Pointer? argPointer;
        /// <summary>
        /// Present for round/divide/toDecimal: the fractional-digit count
        /// (Int; runtime-validated to 0..28 with a distinct error).
        /// </summary>
        public Pointer? digitsPointer;
    }

    /// <summary>
    /// Info shape for <c>mathOp</c>: a numeric builtin on the <c>Math</c>
    /// namespace (<c>Min</c>/<c>Max</c>/<c>Clamp</c>/<c>Round</c>/
    /// <c>Floor</c>/<c>Ceiling</c>/<c>Truncate</c>/<c>Abs</c>/<c>Sign</c>/
    /// <c>Sqrt</c> — P69 §4). Mirrors TS-side
    /// <c>INSFunctionMathOpInfo</c>. Static-call shape — argument pointers
    /// only, no receiver — like
    /// <see cref="FunctionVectorConstructorInfo"/> rather than the
    /// receiver-style <see cref="FunctionStringOpInfo"/> /
    /// <see cref="FunctionDecimalOpInfo"/>.
    /// </summary>
    public class FunctionMathOpInfo
    {
        /// <summary>One of <see cref="MathOpKind"/>.</summary>
        public string op = null!;
        /// <summary>
        /// One pointer per declared argument, in source order (1 for the
        /// unary ops, 2 for min/max, 3 for clamp).
        /// </summary>
        public Pointer[] argPointers = null!;
        /// <summary>
        /// TS-side <c>decimal?: true</c> — when true, the arguments are
        /// canonical decimal strings and the op runs on the exact decimal
        /// core (<see cref="NeoDecimalMath"/>), the same stamp arithmetic
        /// operations carry; absence means the IEEE double path. The TS-side
        /// name <c>decimal</c> is a C# keyword —
        /// <see cref="JsonPropertyAttribute"/> keeps the wire form unchanged
        /// (the <c>else</c>/<c>elseInstructions</c> precedent).
        /// </summary>
        [JsonProperty("decimal")]
        public bool? isDecimal;
        /// <summary>
        /// TS-side <c>numeric?: "int"</c>: the operands are int, so the op
        /// follows the int overload (P127 §3.1), as <c>Math.Abs(int.MinValue)</c>
        /// throwing <c>NeoOverflowError</c> does.
        /// </summary>
        public ArithmeticNumeric? numeric;
        // Evaluator cache for op, parsed once.
        internal MathOp parsedOp;
        // Evaluator cache: the arity a float op checked once, or 0.
        internal byte floatArity;
    }

    /// <summary>A parsed <see cref="MathOpKind"/>.</summary>
    internal enum MathOp : byte
    {
        Unresolved,
        Min,
        Max,
        Clamp,
        Round,
        Floor,
        Ceiling,
        Truncate,
        Abs,
        Sign,
        Sqrt,
        Pow,
        Exp,
        Log,
        Log10,
        Sin,
        Cos,
        Tan,
        Asin,
        Acos,
        Atan,
        Atan2,
        Lerp,
        InverseLerp,
        MoveTowards,
        Repeat,
        PingPong,
        Unknown,
    }

    /// <summary>
    /// Info shape for <c>listRepeat</c>: <c>List.Repeat(value, count)</c>
    /// (P71 §4). Mirrors TS-side <c>INSFunctionListRepeatInfo</c>.
    /// Static-call shape — argument pointers only, no receiver — like
    /// <see cref="FunctionMathOpInfo"/>, but the two operands are named
    /// rather than positional because they play different roles and the
    /// evaluation order between them (value, then count) is part of the
    /// contract.
    /// </summary>
    public class FunctionListRepeatInfo
    {
        /// <summary>Pointer producing the repeated value. Evaluated once.</summary>
        public Pointer valuePointer = null!;
        /// <summary>
        /// Pointer producing the entry count. Evaluated once, after the value.
        /// </summary>
        public Pointer countPointer = null!;
        /// <summary>
        /// Entry type info for the produced list, post-join. Carried
        /// explicitly because the join result (e.g. <c>float</c> from an
        /// <c>int</c> value in a <c>float</c> context) is a compile-time fact
        /// the evaluators must not re-derive.
        /// </summary>
        public TypeInfo entryTypeInfo = null!;
    }

    /// <summary>
    /// Info shape for <c>textOp</c>: a P115 string or number-text builtin.
    /// Mirrors TS-side <c>INSFunctionTextOpInfo</c>. Static-call shape like
    /// <see cref="FunctionMathOpInfo"/>.
    /// </summary>
    public class FunctionTextOpInfo
    {
        /// <summary>One of <see cref="TextOpKind"/>.</summary>
        public string op = null!;
        /// <summary>
        /// The primitive a number op parses (<c>int</c>, <c>float</c>, or
        /// <c>decimal</c>); absent on string ops.
        /// </summary>
        public string? number;
        /// <summary>
        /// Receiver first for instance members, then arguments in declared
        /// order. Omitted trailing optional arguments are absent.
        /// </summary>
        public Pointer[] argPointers = null!;
        // Evaluator cache: which direct path op and arity take, resolved once.
        internal TextOpCode code;
    }

    /// <summary>How the evaluator runs a <see cref="FunctionTextOpInfo"/>.</summary>
    internal enum TextOpCode : byte
    {
        Unresolved,
        /// <summary>Any other op or arity: the argument array path.</summary>
        General,
        Length,
        IndexOf,
        Substring,
    }

    // ---------- Per-function variants ----------

    public sealed class ClassCloneFunction : Function
    {
        public FunctionClassCloneInfo info = null!;
    }

    public sealed class ClassConstructorFunction : Function
    {
        public FunctionClassConstructorInfo info = null!;
    }

    /// <summary>P67 §4.1 — mirror of <c>INSFunctionVariantInitializeInfo</c>.</summary>
    public class FunctionVariantInitializeInfo
    {
        public Pointer variantPointer = null!;
        public Pointer? rowPointer;
        public ClassTypeInfo schemaClassInfo = null!;
    }

    /// <summary>P67 §4.2 — mirror of <c>INSFunctionVariantApplyInfo</c>.</summary>
    public class FunctionVariantApplyInfo
    {
        public Pointer receiverPointer = null!;
        public Pointer variantPointer = null!;
        public Pointer? rowPointer;
        /// <summary>The RECEIVER's class, which may be a subclass of the variant's (§4.3).</summary>
        public ClassTypeInfo schemaClassInfo = null!;
    }

    public sealed class VariantInitializeFunction : Function
    {
        public FunctionVariantInitializeInfo info = null!;
    }

    public sealed class VariantApplyFunction : Function
    {
        public FunctionVariantApplyInfo info = null!;
    }

    public sealed class DeclaredConstructorFunction : Function
    {
        public DeclaredConstructorInfo info = null!;
    }

    public sealed class SelectFunction : Function
    {
        public FunctionCollectionSelectInfo info = null!;
    }

    public sealed class CollectionBuiltinFunction : Function
    {
        public FunctionCollectionBuiltinInfo info = null!;
    }

    public sealed class FunctionCollectionBuiltinInfo
    {
        public string op = null!;
        public WriteTarget target = null!;
        public Pointer[] args = null!;
        public WriteTarget? destination;
        public bool reference;
    }

    public sealed class CollectionQueryFunction : Function
    {
        public FunctionCollectionQueryInfo info = null!;
    }

    public sealed class FunctionCollectionQueryInfo
    {
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public TypeInfo? lazyElementType;
        public EqualitySite? equality;
        public OrderingSite? ordering;
        public Pointer? capacity;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public TypeInfo? emptyType;
        public bool nullable;
        public bool enumKey;
        public Pointer? seedPointer;
        public FunctionWithReturnType? valueFunction;
        public bool? enumEntries;
        public bool decimalEntries;
        public string op = "";
        public Pointer collectionPointer = null!;
        public FunctionWithReturnType? function;
        public Pointer? countPointer;
        public Pointer? otherPointer;
        public string? keyType;
        /// <summary>ToSet only: entries dedupe by identity (see <see cref="Condition.reference"/>).</summary>
        public bool reference;
    }

    public sealed class FirstFunction : Function
    {
        public FunctionCollectionOptionalBoolInfo info = null!;
    }

    public sealed class FirstOrDefaultFunction : Function
    {
        public FunctionCollectionOptionalBoolInfo info = null!;
    }

    public sealed class WhereFunction : Function
    {
        public FunctionCollectionBoolInfo info = null!;
    }

    public sealed class ContainsFunction : Function
    {
        public FunctionCollectionContainsInfo info = null!;
    }

    public sealed class CountFunction : Function
    {
        public FunctionCollectionOptionalBoolInfo info = null!;
    }

    public sealed class IndexOfFunction : Function
    {
        public FunctionCollectionContainsInfo info = null!;
    }

    public sealed class VisitCountFunction : Function
    {
        public FunctionDialogueMemoryInfo info = null!;
    }

    public sealed class HasVisitedFunction : Function
    {
        public FunctionDialogueMemoryInfo info = null!;
    }

    public sealed class DialogueGroupFunction : Function
    {
        public FunctionDialogueGroupInfo info = null!;
    }

    public sealed class DialogueFunction : Function
    {
        public FunctionDialogueInfo info = null!;
    }

    public sealed class FunctionTupleCreateInfo
    {
        public Pointer[] elementPointers = null!;
        public TupleTypeInfo typeInfo = null!;
        // Evaluator cache: whether typeInfo names no type parameter, so it
        // is its own runtime type. 0 until resolved, then 1 or -1.
        internal sbyte closed;
    }

    public sealed class FunctionTupleElementInfo
    {
        public Pointer tuplePointer = null!;
        public int index;
        public bool optional;
    }

    public sealed class FunctionTupleEqualInfo
    {
        public EqualitySite? equality;
        public Pointer left = null!;
        public Pointer right = null!;
        public TupleTypeInfo typeInfo = null!;
    }

    public sealed class TupleCreateFunction : Function
    {
        public FunctionTupleCreateInfo info = null!;
    }

    public sealed class TupleElementFunction : Function
    {
        public FunctionTupleElementInfo info = null!;
    }

    public sealed class TupleEqualFunction : Function
    {
        public FunctionTupleEqualInfo info = null!;
    }

    public sealed class VectorConstructorFunction : Function
    {
        public FunctionVectorConstructorInfo info = null!;
    }

    public sealed class ImageSliceFunction : Function
    {
        public FunctionImageSliceInfo info = null!;
    }

    public sealed class StringOpFunction : Function
    {
        public FunctionStringOpInfo info = null!;
    }

    public sealed class DecimalOpFunction : Function
    {
        public FunctionDecimalOpInfo info = null!;
    }

    public sealed class BitwiseOpFunction : Function
    {
        public FunctionBitwiseOpInfo info = null!;
    }

    public sealed class VectorOpFunction : Function
    {
        public FunctionVectorOpInfo info = null!;
    }

    public sealed class MathOpFunction : Function
    {
        public FunctionMathOpInfo info = null!;
    }

    public sealed class ListRepeatFunction : Function
    {
        public FunctionListRepeatInfo info = null!;
    }

    public sealed class TextOpFunction : Function
    {
        public FunctionTextOpInfo info = null!;
    }

    public sealed class WorldLayerFunction : Function
    {
        public WorldLayerInfo info = null!;
    }

    public sealed class WorldLayerInfo
    {
        public Pointer receiverPointer = null!;
        public string layerClassId = null!;
        public string source = null!;
    }

    public sealed class ListIndexFunction : Function
    {
        public FunctionListIndexInfo info = null!;
    }

    public class FunctionConverter : DiscriminatedConverter<Function>
    {
        protected override void ValidateObject(JObject obj, Type concrete)
        {
            if (concrete == typeof(ContainsFunction) && obj["info"] is JObject contains && contains.Property("keys") is not null)
            {
                if (contains["keys"]?.Type != JTokenType.Boolean || contains.Value<bool>("keys") != true || contains.Property("equality") is not null)
                    throw new JsonSerializationException("contains keys must be true and cannot accompany equality.");
            }
            if (concrete == typeof(TupleCreateFunction) || concrete == typeof(TupleElementFunction) || concrete == typeof(TupleEqualFunction))
            {
                if (obj["info"] is not JObject tupleInfo)
                    throw new JsonSerializationException("Tuple operation requires info.");
                if (concrete == typeof(TupleElementFunction))
                {
                    if (tupleInfo["index"]?.Type != JTokenType.Integer)
                        throw new JsonSerializationException("tupleElement requires an integer index.");
                    if (tupleInfo["optional"] is { } optionalTuple
                        && (optionalTuple.Type != JTokenType.Boolean || !optionalTuple.Value<bool>()))
                        throw new JsonSerializationException("tupleElement optional must be true when present.");
                }
                return;
            }
            if (concrete == typeof(BitwiseOpFunction))
            {
                if (obj["info"] is not JObject bitwiseInfo)
                    throw new JsonSerializationException("bitwiseOp requires info.");
                if (bitwiseInfo["op"]?.Type != JTokenType.String)
                    throw new JsonSerializationException("bitwiseOp requires a string operation.");
                if (bitwiseInfo["argPointers"] is not JArray)
                    throw new JsonSerializationException("bitwiseOp requires an argument pointer array.");
                return;
            }
            if (concrete != typeof(VectorOpFunction))
                return;
            if (obj["info"] is not JObject info || info["kind"]?.Type != JTokenType.String
                || info["op"]?.Type != JTokenType.String || info["argPointers"] is not JArray)
                throw new JsonSerializationException("vectorOp requires string kind/op and an argument pointer array.");
            if (info.TryGetValue("optional", out JToken? optional)
                && (optional.Type != JTokenType.Boolean || optional.Value<bool>() != true))
                throw new JsonSerializationException("vectorOp optional must be true when present.");
        }

        protected override void OnPopulated(JObject obj, Function instance)
        {
            if (instance is TupleCreateFunction create)
            {
                if (create.info?.typeInfo is null)
                    throw new JsonSerializationException("tupleCreate requires typeInfo.");
                if (create.info.elementPointers is null)
                    throw new JsonSerializationException("tupleCreate requires elementPointers.");
                if (create.info.elementPointers.Length != create.info.typeInfo.elements.Length)
                    throw new JsonSerializationException("tupleCreate arity differs from its type.");
                foreach (Pointer? pointer in create.info.elementPointers)
                    if (pointer is null)
                        throw new JsonSerializationException("tupleCreate element pointer is null.");
            }
            if (instance is TupleElementFunction element)
            {
                if (element.info?.tuplePointer is null)
                    throw new JsonSerializationException("tupleElement requires tuplePointer.");
                if (element.info.index < 0)
                    throw new JsonSerializationException("tupleElement index cannot be negative.");
            }
            if (instance is TupleEqualFunction equal)
            {
                if (equal.info?.typeInfo is null)
                    throw new JsonSerializationException("tupleEqual requires typeInfo.");
                if (equal.info.left is null)
                    throw new JsonSerializationException("tupleEqual requires left.");
                if (equal.info.right is null)
                    throw new JsonSerializationException("tupleEqual requires right.");
            }
            if (instance is BitwiseOpFunction bitwise)
            {
                string? error = bitwise.info is null ? "bitwiseOp requires info." : bitwise.info.ValidationError();
                if (error is not null)
                    throw new JsonSerializationException(error);
            }
            if (instance is VectorOpFunction vector)
            {
                string? error = vector.info is null ? "vectorOp requires info." : vector.info.ValidationError();
                if (error is not null)
                    throw new JsonSerializationException(error);
            }
        }

        protected override Type? ResolveSubclass(JToken discriminator)
        {
            switch (discriminator.Value<string>())
            {
                case FunctionKind.ClassClone:
                    return typeof(ClassCloneFunction);
                case FunctionKind.ClassConstructor:
                    return typeof(ClassConstructorFunction);
                case FunctionKind.DeclaredConstructor:
                    return typeof(DeclaredConstructorFunction);
                case FunctionKind.Select:
                    return typeof(SelectFunction);
                case FunctionKind.CollectionBuiltin:
                    return typeof(CollectionBuiltinFunction);
                case FunctionKind.CollectionQuery:
                    return typeof(CollectionQueryFunction);
                case FunctionKind.First:
                    return typeof(FirstFunction);
                case FunctionKind.FirstOrDefault:
                    return typeof(FirstOrDefaultFunction);
                case FunctionKind.Where:
                    return typeof(WhereFunction);
                case FunctionKind.Contains:
                    return typeof(ContainsFunction);
                case FunctionKind.Count:
                    return typeof(CountFunction);
                case FunctionKind.IndexOf:
                    return typeof(IndexOfFunction);
                case FunctionKind.VisitCount:
                    return typeof(VisitCountFunction);
                case FunctionKind.HasVisited:
                    return typeof(HasVisitedFunction);
                case FunctionKind.DialogueGroup:
                    return typeof(DialogueGroupFunction);
                case FunctionKind.Dialogue:
                    return typeof(DialogueFunction);
                case FunctionKind.TupleCreate:
                    return typeof(TupleCreateFunction);
                case FunctionKind.TupleElement:
                    return typeof(TupleElementFunction);
                case FunctionKind.TupleEqual:
                    return typeof(TupleEqualFunction);
                case FunctionKind.VectorConstructor:
                    return typeof(VectorConstructorFunction);
                case FunctionKind.ImageSlice:
                    return typeof(ImageSliceFunction);
                case FunctionKind.StringOp:
                    return typeof(StringOpFunction);
                case FunctionKind.DecimalOp:
                    return typeof(DecimalOpFunction);
                case FunctionKind.BitwiseOp:
                    return typeof(BitwiseOpFunction);
                case FunctionKind.VectorOp:
                    return typeof(VectorOpFunction);
                case FunctionKind.MathOp:
                    return typeof(MathOpFunction);
                case FunctionKind.ListRepeat:
                    return typeof(ListRepeatFunction);
                case FunctionKind.TextOp:
                    return typeof(TextOpFunction);
                case FunctionKind.WorldLayer:
                    return typeof(WorldLayerFunction);
                case FunctionKind.ListIndex:
                    return typeof(ListIndexFunction);
                case FunctionKind.VariantInitialize:
                    return typeof(VariantInitializeFunction);
                case FunctionKind.VariantApply:
                    return typeof(VariantApplyFunction);
                default:
                    return null;
            }
        }
    }
}
