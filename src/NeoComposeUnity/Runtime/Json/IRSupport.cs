// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace NeoCompose.Runtime.Json
{
    // -----------------------------------------------------------------------
    // Discriminator string constants.
    // The TS side uses string-valued enums (NSPointerType, NSInstructionType,
    // etc.) whose JSON values are the lowercase variant names. C# stores the
    // discriminator as `string` and exposes these constants for comparison.
    // -----------------------------------------------------------------------

    public static class PointerKind
    {
        public const string Let = "let";
        public const string PrimitiveMember = "primitiveMember";
        public const string GlobalizationMember = "globalizationMember";
        public const string Reference = "reference";
        public const string Variable = "variable";
        public const string Value = "value";
        public const string Operation = "operation";
        public const string Function = "function";
        public const string KeyOf = "keyOf";
        public const string ListLiteral = "listLiteral";
        public const string DictLiteral = "dictLiteral";
        public const string CollectionComparer = "collectionComparer";
        public const string ForceUnwrap = "forceUnwrap";
        public const string IsCheck = "isCheck";
        public const string CallGetter = "callGetter";
        public const string Coalesce = "coalesce";
        /// <summary>Lazy <c>condition ? whenTrue : whenFalse</c> (revision 12).</summary>
        public const string Conditional = "conditional";
        public const string Range = "range";
        public const string SequenceConversion = "sequenceConversion";
        public const string SwitchExpression = "switchExpression";
        public const string ObjectInitializer = "objectInitializer";
        /// <summary>Creates a NeoDelegate with explicit by-value captures.</summary>
        public const string DelegateClosure = "delegateClosure";
        public const string MemberTarget = "memberTarget";
        public const string ToBool = "toBool";
        public const string Stringify = "stringify";
        public const string CallFunction = "callFunction";
        public const string TileConvert = "tileConvert";
        public const string CallDelegate = "callDelegate";
        /// <summary>
        /// P62 §3.1 — fires every listener of an NSAction value in stored
        /// order. Statement-only: an action is void by construction, so this
        /// pointer only ever appears as a function-call instruction's
        /// <c>call</c>.
        /// </summary>
        public const string CallAction = "callAction";
        public const string FunctionErrorCheck = "functionErrorCheck";
        public const string StaticMember = "staticMember";
        /// <summary>
        /// P67 §6 — a variant reference: the `{classId, variantId}` pair a
        /// `&lt;Class&gt;.Variants.&lt;Path&gt;.&lt;Name&gt;` path resolves to.
        /// A null `variantId` is the reserved base selection. Compiler
        /// Revision 10 introduced the pointer; revision 11 adds its optional
        /// lookup-row identity.
        /// </summary>
        public const string Variant = "variant";
        /// <summary>
        /// P112 §5.3. The id of the row a place names: a member read, a
        /// static member, or a value id.
        /// </summary>
        public const string RowOf = "rowOf";
        /// <summary>P112 §5.3. The target a reference names; a write through it targets the slot.</summary>
        public const string Deref = "deref";
        /// <summary>P127 §1.2. Converts a value to <c>object</c>, <c>ValueType</c>, <c>Enum</c> or an interface.</summary>
        public const string Box = "box";
        /// <summary>P127 §4.1. A reference cast, unboxing or <c>as</c>.</summary>
        public const string Cast = "cast";
        /// <summary>P127 §3.3. An explicit numeric or enum conversion.</summary>
        public const string Convert = "convert";
        /// <summary>P127 §4.1. <c>default</c> of a type naming a type parameter.</summary>
        public const string Default = "default";
        /// <summary>P127 §2. <c>typeof</c>.</summary>
        public const string TypeOf = "typeOf";
        /// <summary>P127 §1.1. An <c>object</c> member no authored member shadows.</summary>
        public const string ObjectMember = "objectMember";
        /// <summary>P127 §2. A member of a <c>Type</c> value.</summary>
        public const string TypeMember = "typeMember";
        /// <summary>P127 §1.2. <c>new object()</c>.</summary>
        public const string NewObject = "newObject";
        /// <summary>P127 §4.4. A value-producing <c>++</c> or <c>--</c>.</summary>
        public const string Increment = "increment";
        /// <summary>P127 §4.6. An interpolation hole or concatenation operand as text.</summary>
        public const string Format = "format";
        public const string Out = "out";
    }

    public static class InstructionKind
    {
        public const string Debug = "debug";
        public const string Variable = "variable";
        public const string If = "if";
        public const string Return = "return";
        public const string Throw = "throw";
        public const string Rethrow = "rethrow";
        public const string Assign = "assign";
        public const string CollectionCall = "collectionCall";
        public const string FunctionCall = "functionCall";
        public const string While = "while";
        public const string DoWhile = "doWhile";
        public const string For = "for";
        public const string ForEach = "forEach";
        public const string YieldReturn = "yieldReturn";
        public const string YieldBreak = "yieldBreak";
        public const string Break = "break";
        public const string Continue = "continue";
        public const string Switch = "switch";
        public const string Try = "try";
        /// <summary>P62 §3.2 — <c>action += listener</c>.</summary>
        public const string AddActionListener = "addActionListener";
        /// <summary>P62 §3.2 — <c>action -= listener</c>.</summary>
        public const string RemoveActionListener = "removeActionListener";
        public const string AddChangeListener = "addChangeListener";
        public const string RemoveChangeListener = "removeChangeListener";
        public const string ClearChangeListeners = "clearChangeListeners";
    }

    public static class OperationKind
    {
        public const string Arithmetic = "arithmetic";
        public const string Boolean = "boolean";
    }

    public static class ArithmeticOpKind
    {
        public const string Addition = "+";
        public const string Subtraction = "-";
        public const string Division = "/";
        public const string Multiplication = "*";
        public const string Remainder = "%";
    }

    /// <summary>
    /// The static type of a numeric arithmetic operation. NeoScript
    /// <c>float</c> is 32-bit, so each float step rounds to it, and
    /// <c>int</c> division truncates toward zero.
    /// </summary>
    [JsonConverter(typeof(StringEnumConverter), typeof(CamelCaseNamingStrategy))]
    public enum ArithmeticNumeric
    {
        Int,
        Float,
    }

    public static class OperatorKind
    {
        public const string GreaterThan = "greaterThan";
        public const string GreaterThanOrEqualTo = "greaterThanOrEqualTo";
        public const string LessThan = "lessThan";
        public const string LessThanOrEqualTo = "lessThanOrEqualTo";
        public const string EqualTo = "equalTo";
        public const string DoesNotEqual = "doesNotEqual";
    }

    public static class LogicalOpKind
    {
        public const string And = "&&";
        public const string Or = "||";
    }

    public static class FunctionKind
    {
        public const string ClassClone = "classClone";
        public const string ClassConstructor = "classConstructor";
        /// <summary>
        /// P43 §6.1 — <c>new Foo(Named: …)</c> against a class that declares
        /// constructors. Distinct from <see cref="ClassConstructor"/>, which
        /// stays the schema-derived positional form used by classes that
        /// declare none.
        /// </summary>
        public const string DeclaredConstructor = "declaredConstructor";
        public const string Select = "select";
        public const string First = "first";
        public const string FirstOrDefault = "firstOrDefault";
        public const string CollectionQuery = "collectionQuery";
        public const string CollectionBuiltin = "collectionBuiltin";
        public const string Where = "where";
        public const string Contains = "contains";
        public const string Count = "count";
        public const string IndexOf = "indexOf";
        public const string VisitCount = "visitCount";
        public const string HasVisited = "hasVisited";
        /// <summary>P105 §2.5 — a request on a standard or lookup dialogue group.</summary>
        public const string DialogueGroup = "dialogueGroup";
        /// <summary>P105 §2.5 — a request for a dialogue by id.</summary>
        public const string Dialogue = "dialogue";
        public const string TupleCreate = "tupleCreate";
        public const string TupleElement = "tupleElement";
        public const string TupleEqual = "tupleEqual";
        public const string VectorConstructor = "vectorConstructor";
        /// <summary>P42 §2.3 — <c>Images.&lt;Name&gt;.Slice(n)</c>.</summary>
        public const string ImageSlice = "imageSlice";
        public const string StringOp = "stringOp";
        public const string DecimalOp = "decimalOp";
        /// <summary>
        /// P69 §4 — <c>Math.&lt;Fn&gt;(…)</c>. A compiler intrinsic with no
        /// schema record behind it: <c>Math</c> is a builtin namespace, never
        /// a class.
        /// </summary>
        public const string MathOp = "mathOp";
        public const string BitwiseOp = "bitwiseOp";
        public const string VectorOp = "vectorOp";
        /// <summary>
        /// P71 §4 — <c>List.Repeat(value, count)</c>. Like
        /// <see cref="MathOp"/> a compiler intrinsic with no schema record
        /// behind it: <c>List</c> is a builtin type, and this is its one
        /// static factory.
        /// </summary>
        public const string ListRepeat = "listRepeat";
        /// <summary>
        /// P115 §4.1 — a string-library or number-text builtin: string
        /// members, <c>string</c> statics, and number
        /// <c>Parse</c>/<c>TryParse</c>/<c>ToString(format)</c>.
        /// </summary>
        public const string TextOp = "textOp";
        public const string WorldLayer = "worldLayer";
        public const string ListIndex = "listIndex";
        /// <summary>
        /// P67 §4.1 — `&lt;variant&gt;.Initialize()`: the Initialize closure,
        /// then Overrides, then ChildOverrides. Distinct from reading the
        /// variant graph's own `Initialize` NeoDelegate member, which would run
        /// step 1 alone.
        /// </summary>
        public const string VariantInitialize = "variantInitialize";
        /// <summary>
        /// P67 §4.2 — `&lt;source&gt;.ToVariant(&lt;variant&gt;)`: the Apply
        /// closure when declared, then Overrides, then ChildOverrides. Always
        /// in place; the value is the receiver.
        /// </summary>
        public const string VariantApply = "variantApply";
    }

    public static class ListIndexKeyKind
    {
        public const string String = "string";
        public const string Enum = "enum";
    }

    /// <summary>
    /// Wire values of the TS-side <c>TNSStringOp</c> union — the ops a
    /// <c>stringOp</c> function IR node may carry.
    /// </summary>
    public static class StringOpKind
    {
        public const string ToLower = "toLower";
        public const string ToUpper = "toUpper";
        public const string Trim = "trim";
        public const string Replace = "replace";
        public const string StartsWith = "startsWith";
        public const string EndsWith = "endsWith";
    }

    /// <summary>
    /// Wire values of the TS-side <c>TNSDecimalOp</c> union — the ops a
    /// <c>decimalOp</c> function IR node may carry
    /// (specs/decimal-member.md decision 7).
    /// </summary>
    public static class DecimalOpKind
    {
        public const string Round = "round";
        public const string Divide = "divide";
        public const string ToFloat = "toFloat";
        public const string ToDecimal = "toDecimal";
    }

    /// <summary>
    /// Wire values of the TS-side <c>TNSMathOp</c> union — the ops a
    /// <c>mathOp</c> function IR node may carry (P69 §4). The C#-cased
    /// spelling authors write (<c>Math.Ceiling</c>) is the display name; the
    /// wire value stays lowercase like every other op union.
    /// </summary>
    public static class MathOpKind
    {
        public const string Min = "min";
        public const string Max = "max";
        public const string Clamp = "clamp";
        public const string Round = "round";
        public const string Floor = "floor";
        public const string Ceiling = "ceiling";
        public const string Truncate = "truncate";
        public const string Abs = "abs";
        public const string Sign = "sign";
        public const string Sqrt = "sqrt";
        public const string Pow = "pow";
        public const string Exp = "exp";
        public const string Log = "log";
        public const string Log10 = "log10";
        public const string Sin = "sin";
        public const string Cos = "cos";
        public const string Tan = "tan";
        public const string Asin = "asin";
        public const string Acos = "acos";
        public const string Atan = "atan";
        public const string Atan2 = "atan2";
        public const string Lerp = "lerp";
        public const string InverseLerp = "inverselerp";
        public const string MoveTowards = "movetowards";
        public const string Repeat = "repeat";
        public const string PingPong = "pingpong";

    }

    /// <summary>
    /// Wire values of the TS-side <c>TNSTextStringOp</c> and
    /// <c>TNSTextNumberOp</c> unions — the ops a <c>textOp</c> function IR
    /// node may carry (P115 §4.1).
    /// </summary>
    public static class TextOpKind
    {
        public const string Length = "length";
        public const string Substring = "substring";
        public const string IndexOf = "indexOf";
        public const string LastIndexOf = "lastIndexOf";
        public const string Split = "split";
        public const string PadLeft = "padLeft";
        public const string PadRight = "padRight";
        public const string TrimStart = "trimStart";
        public const string TrimEnd = "trimEnd";
        public const string Join = "join";
        public const string IsNullOrEmpty = "isNullOrEmpty";
        public const string IsNullOrWhiteSpace = "isNullOrWhiteSpace";
        public const string Parse = "parse";
        public const string TryParse = "tryParse";
    }

    public static class WritabilityKind
    {
        public const string Local = "local";
        public const string Save = "save";
        public const string Session = "session";
        public const string Immutable = "immutable";
        public const string ImmutableToSaveLookup = "immutableToSaveLookup";
        public const string ImmutableToSessionLookup = "immutableToSessionLookup";
        public const string Runtime = "runtime";
        public const string ReadOnly = "readOnly";
        public const string Setter = "setter";
    }

    public static class CollectionMutationKind
    {
        public const string Sort = "Sort";
        public const string Add = "Add";
        public const string Insert = "Insert";
        public const string Remove = "Remove";
        public const string RemoveAt = "RemoveAt";
        public const string Clear = "Clear";
        public const string Reverse = "Reverse";
    }

    public static class FunctionErrorCheckKind
    {
        public const string Throws = "throws";
        public const string DoesNotThrow = "doesNotThrow";
    }

    // -----------------------------------------------------------------------
    // Small POCOs supporting the IR. These mirror TS-side helper interfaces
    // that aren't themselves discriminated unions — they're concrete shapes
    // referenced by Pointer / Instruction / Operation / Function variants.
    // -----------------------------------------------------------------------

    /// <summary>
    /// Variable bound into a function's scope. Mirrors TS-side
    /// <c>INSVariable</c>. All fields required.
    /// </summary>
    public class Variable
    {
        [Newtonsoft.Json.JsonIgnore] internal NeoScript.NeoScriptVariableBinding? runtimeBinding;
        public string id = null!;
        public TypeInfo typeInfo = null!;
        public Pointer pointer = null!;
    }

    /// <summary>
    /// Literal value expression. Mirrors TS-side <c>INSValue</c>. The
    /// inner <see cref="value"/> is the polymorphic primitive payload
    /// (bool / int / float / string / null) — surfaced as
    /// <see cref="JToken"/> so callers dispatch on
    /// <see cref="typeInfo"/>. The TS-side <c>value: TValue</c> is
    /// required, but the wire payload may legitimately be JSON
    /// <c>null</c> (for Null-typed values), so the JToken is nullable.
    /// </summary>
    public class Value
    {
        public TypeInfo typeInfo = null!;
        public JToken? value;
    }

    /// <summary>
    /// An IR node that caches a client's schema resolution. Clients share
    /// a project's IR, so the client that filled the cache clears it when it
    /// is disposed or its schema resolutions are invalidated.
    /// </summary>
    internal interface ISchemaResolutionSite
    {
        void ForgetResolution();
    }

    /// <summary>
    /// <c>pointer[key]</c> indexing — mirrors TS-side <c>INSKeyOf</c>.
    /// </summary>
    public class KeyOf : ISchemaResolutionSite
    {
        public Pointer pointer = null!;
        public Pointer key = null!;

        /// <summary>The key came from this dictionary's deconstructing foreach.</summary>
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool storedKey;

        /// <summary>The runtime's schema entries for this read, one per receiver Class.</summary>
        [JsonIgnore]
        internal NeoScript.NSGetterEvaluator.MemberSiteTarget? resolvedMembers;

        /// <summary>Detached objects' slot for this read or write, one per object plan.</summary>
        [JsonIgnore]
        internal NeoScript.NSGetterEvaluator.DetachedSlotSite? detachedSlots;

        /// <summary>The property setter this write dispatches to, one per receiver Class.</summary>
        [JsonIgnore]
        internal NeoScript.NSGetterEvaluator.SetterSiteTarget? setters;

        /// <summary>The held write batch shape (<see cref="NeoWriteBatch.Shape"/>) under which this read can't reach a pending collection.</summary>
        [JsonIgnore]
        internal int pendingUnreachedShape;

        void ISchemaResolutionSite.ForgetResolution()
        {
            resolvedMembers = null;
            detachedSlots = null;
            setters = null;
        }
    }

    /// <summary>
    /// Per-entry pair for the <c>dictLiteral</c> Pointer variant.
    /// Mirrors the inline TS shape <c>{ key, value }[]</c> on
    /// <c>INSPointerDictLiteral.entries</c>.
    /// </summary>
    public class DictLiteralPair
    {
        public Pointer key = null!;
        public Pointer value = null!;
    }

    /// <summary>
    /// Arithmetic operation info. Mirrors TS-side
    /// <c>INSArithmeticOperationInfo</c>.
    /// </summary>
    public class ArithmeticOpInfo
    {
        /// <summary>One of <see cref="ArithmeticOpKind"/>.</summary>
        public string type = null!;
        public Pointer[] pointers = null!;
        /// <summary>
        /// TS-side <c>decimal?: boolean</c> — when true, this operation is
        /// Decimal-typed and evaluates over canonical decimal strings via
        /// <see cref="NeoDecimalMath"/> (specs/decimal-member.md
        /// decision 7). Only <c>+</c>/<c>-</c>/<c>*</c> ever carry the
        /// stamp (the compiler rejects <c>/</c> and <c>%</c> on decimals).
        /// The TS-side name <c>decimal</c> is a C# keyword —
        /// <see cref="JsonPropertyAttribute"/> keeps the wire form
        /// unchanged (the <c>else</c>/<c>elseInstructions</c> precedent).
        /// </summary>
        [JsonProperty("decimal")]
        public bool? isDecimal;
        /// <summary>
        /// TS-side <c>numeric?: "int" | "float"</c>. Absent on string,
        /// decimal, and untyped operations.
        /// </summary>
        public ArithmeticNumeric? numeric;
        /// <summary>
        /// TS-side <c>checked?: true</c>, only with <c>numeric: "int"</c>:
        /// an int result outside the int range throws <c>NeoOverflowError</c>
        /// instead of wrapping (P127 §3.1). <c>checked</c> is a C# keyword.
        /// </summary>
        [JsonProperty("checked")]
        public bool? isChecked;
        // Evaluator cache for the fields above, resolved once.
        internal ArithmeticCode code;
        // Evaluator cache: the two-operand step an Operands code folds with.
        internal ArithmeticCode foldCode;
        // Evaluator scratch: the operand array a mixed fold reuses, absent while in use.
        internal object?[]? operandBuffer;
    }

    /// <summary>How the evaluator runs an <see cref="ArithmeticOpInfo"/>.</summary>
    internal enum ArithmeticCode : byte
    {
        Unresolved,
        /// <summary>Decimal, or not two operands.</summary>
        Operands,
        /// <summary>Two operands of an untyped or unknown operator.</summary>
        Binary,
        /// <summary>Two operands of a + with no numeric stamp: text joins here.</summary>
        UntypedAdd,
        IntAdd,
        IntSubtract,
        IntMultiply,
        IntDivide,
        IntRemainder,
        IntAddChecked,
        IntSubtractChecked,
        IntMultiplyChecked,
        FloatAdd,
        FloatSubtract,
        FloatMultiply,
        FloatDivide,
        FloatRemainder,
    }

    /// <summary>
    /// Comparison condition. Mirrors TS-side <c>INSCondition</c>.
    /// </summary>
    public class Condition
    {
        public TypeInfo? operandType;
        public bool @delegate;
        /// <summary>One of <see cref="OperatorKind"/>.</summary>
        public string type = null!;
        public Pointer operand1 = null!;
        public Pointer operand2 = null!;
        /// <summary>
        /// TS-side <c>decimal?: boolean</c> — when true, this comparison is
        /// exact decimal: operands are canonical decimal strings compared
        /// scale-blind via <see cref="NeoDecimalMath.Compare"/>
        /// ("1.10" == "1.1" is true). Wire name preserved per the
        /// <c>else</c>/<c>elseInstructions</c> precedent.
        /// </summary>
        [JsonProperty("decimal")]
        public bool? isDecimal;
        /// <summary>
        /// TS-side <c>reference?: true</c> — set when the compiler typed the
        /// operands as a Class, interface, or collection: they are equal only
        /// when they are the same value (one value id, or one detached
        /// instance).
        /// </summary>
        public bool reference;
        // Evaluator cache for type, parsed once.
        internal ComparisonOp comparison;
        // Evaluator cache: the expression a compiled `(expression) == true` tests.
        internal BooleanExpression? tested;
        // Evaluator cache: a comparison that reads both operands as they are,
        // with no typed, delegate, decimal or array-literal handling.
        internal bool plain;
        // Evaluator cache: the operand of an equality that is an enum literal.
        internal Pointer? enumOption;
    }

    /// <summary>A parsed <see cref="OperatorKind"/>.</summary>
    internal enum ComparisonOp : byte
    {
        Unresolved,
        EqualTo,
        DoesNotEqual,
        GreaterThan,
        GreaterThanOrEqualTo,
        LessThan,
        LessThanOrEqualTo,
        Unknown,
    }

    /// <summary>
    /// Logical link onto another boolean expression. Mirrors TS-side
    /// <c>INSLogicalConnective</c>.
    /// </summary>
    public class LogicalConnective
    {
        /// <summary>One of <see cref="LogicalOpKind"/>.</summary>
        public string type = null!;
        public BooleanExpression to = null!;
    }

    /// <summary>
    /// Top-level boolean expression — a single condition plus an
    /// optional linked-list tail. Mirrors TS-side
    /// <c>INSBooleanExpression</c>. <see cref="connective"/> is
    /// <c>connective?: INSLogicalConnective | null</c> on the wire —
    /// nullable here.
    /// </summary>
    public class BooleanExpression
    {
        public Condition condition = null!;
        public LogicalConnective? connective;
    }

    /// <summary>
    /// One branch of an <c>if</c> instruction. Mirrors TS-side
    /// <c>INSConditionalBranch</c>.
    /// </summary>
    public class ConditionalBranch
    {
        public BooleanExpression expression = null!;
        public Instruction[] instructions = null!;
    }

    /// <summary>
    /// Assignment / collection-call target. Mirrors TS-side
    /// <c>INSWriteTarget</c>.
    /// </summary>
    public class WriteTarget
    {
        public Pointer pointer = null!;
        public TypeInfo typeInfo = null!;
        /// <summary>One of <see cref="WritabilityKind"/>.</summary>
        public string? writability;
        // Evaluator cache: 1 when writability is ReadOnly, -1 otherwise, 0 until read.
        internal sbyte readOnly;
    }

    /// <summary>
    /// Function with a typed return — used both as the top-level
    /// <c>TNSGetter</c> shape and as the lambda body inside collection
    /// functions (Where/Select/etc.). Mirrors TS-side
    /// <c>INSFunctionWithReturnType</c>.
    /// </summary>
    public sealed class GeneratorBody
    {
        public string kind = null!;
        public TypeInfo elementType = null!;
    }

    public class FunctionWithReturnType
    {
        public NeoScriptSourceInfo? source;
        [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
        public GeneratorBody? generator;
        /// <summary>The instructions the runtime has validated for execution, so a body whose instructions were replaced validates again. The compiler revision stamp is still checked on every execution.</summary>
        [Newtonsoft.Json.JsonIgnore]
        internal Instruction[]? validatedInstructions;
        [Newtonsoft.Json.JsonIgnore]
        internal object? validatedSequenceSchema;

        /// <summary>
        /// The expression <see cref="validatedInstructions"/> only return,
        /// for a non-generator body with a return type; null for any other
        /// body. Read it through <see cref="ReturnExpression"/>.
        /// </summary>
        [Newtonsoft.Json.JsonIgnore]
        internal Pointer? returnExpression;

        /// <summary>
        /// The expression this body only returns, so an immediate call
        /// evaluates it without a statement block; null until the body is
        /// validated, and for any other body.
        /// </summary>
        [Newtonsoft.Json.JsonIgnore]
        internal Pointer? ReturnExpression =>
            HasValidatedBody ? returnExpression : null;

        internal bool HasValidatedBody => compilerRevision == CurrentCompilerRevision
            && ReferenceEquals(validatedInstructions, instructions);

        /// <summary>
        /// The schema resolution <see cref="pureGetter"/> was found under:
        /// it names field members whose kinds the schema decides.
        /// </summary>
        [Newtonsoft.Json.JsonIgnore]
        internal object? pureGetterSchema;

        /// <summary>
        /// Whether this getter body only combines its receiver's own
        /// primitive fields and getters, so its result may be cached against
        /// the receiver's write stamp.
        /// </summary>
        [Newtonsoft.Json.JsonIgnore]
        internal bool pureGetter;

        /// <summary>This body's parameter and local slots, built on its first pooled-scope execution.</summary>
        [Newtonsoft.Json.JsonIgnore]
        internal NeoScript.NeoScriptScopeLayout? scopeLayout;

        /// <summary>What this body fixes as a collection callback; built on first use.</summary>
        [Newtonsoft.Json.JsonIgnore]
        internal NeoScript.NSGetterEvaluator.CollectionCallbackShape? collectionCallbackShape;

        /// <summary>Whether the body reads <c>this</c> or a constructor argument, as an initializer; built on first use.</summary>
        [Newtonsoft.Json.JsonIgnore]
        internal bool? readsInstanceParameters;

        /// <summary>
        /// The only NeoScript compiler revision this runtime executes.
        /// Revision history: revision 1 is the original wire shape;
        /// revision 2 pins declaration member ids on member pointers;
        /// revision 3 adds the P43 <c>declaredConstructor</c> function kind;
        /// revision 4 adds P50 loop and loop-control instructions;
        /// revision 5 adds the P51
        /// <c>switch</c> instruction; revision 6 adds the P52
        /// <c>try</c> instruction; revision 7 adds first-class delegate calls;
        /// revision 8 adds the P62 NSAction listener instructions and the
        /// <c>callAction</c> pointer; revision 9 adds provenance-aware
        /// <c>Reference&lt;T&gt;</c> pointers; revision 10 adds the P67
        /// <c>variant</c> pointer and the <c>variantInitialize</c> /
        /// <c>variantApply</c> intrinsics; revision 11 adds P68 lookup-row
        /// pointers; revision 12 adds the lazy <c>conditional</c> pointer and
        /// explicit captured <c>delegateClosure</c> values and dynamic generic
        /// <c>Equals</c> fallback dispatch; revision 13 adds the list
        /// <c>indexOf</c> intrinsic and predicate-bearing <c>count</c> shape;
        /// revision 15 adds the <c>tileConvert</c> pointer; revision 16 adds
        /// <c>reference</c> identity equality; revision 17 adds typed
        /// <c>numeric</c> arithmetic with 32-bit float rounding; revision 18
        /// identifies structured leaf assignment receivers for validation;
        /// revision 19 was shipped and retired by the earlier main recompile;
        /// revision 20 adds P127 interface parity, generic math, boxing,
        /// comparer and globalization semantics.
        /// </summary>
        public const int CurrentCompilerRevision = 20;

        /// <summary>
        /// Required on every body this runtime executes: it must equal
        /// <see cref="CurrentCompilerRevision"/> exactly. Nullable only
        /// because the JSON wire shape may omit the property; an absent stamp
        /// is rejected at execution rather than treated as an older revision.
        /// Every revision bump recompiles the whole deployment fleet, so a
        /// stale stamp means the export predates this SDK.
        /// </summary>
        public int? compilerRevision;
        public Variable[] parameters = null!;
        public Instruction[] instructions = null!;
        public TypeInfo typeInfo = null!;
    }
}
