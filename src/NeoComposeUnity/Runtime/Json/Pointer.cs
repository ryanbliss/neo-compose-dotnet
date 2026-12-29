// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NeoCompose.Runtime.Json
{
    /// <summary>
    /// Abstract base for the TS-side <c>TNSPointer</c> discriminated
    /// union. See the subclasses below for each concrete variant.
    /// Newtonsoft dispatches on the string <see cref="type"/> via
    /// {@link PointerConverter}.
    /// </summary>
    [JsonConverter(typeof(PointerConverter))]
    public abstract class Pointer
    {
        /// <summary>One of <see cref="PointerKind"/>.</summary>
        public string type = null!;
        public NeoScriptSourcePosition? source;

        /// <summary>
        /// Stable source location for call pointers. Kept on the base shape so
        /// instruction consumers can resume either a statically resolved
        /// function call or a runtime delegate call without narrowing first.
        /// Non-call pointers leave it null and omit it from JSON.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public virtual string? callSiteId
        {
            get; set;
        }
    }

    /// <summary>Mirror of <c>INSPointerReference</c>.</summary>
    public sealed class ReferencePointer : Pointer, ISchemaResolutionSite
    {
        public string valueId = null!;

        /// <summary>The evaluator's value node for <see cref="valueId"/>.</summary>
        [JsonIgnore]
        internal NeoValueNodeSite? valueNode;

        void ISchemaResolutionSite.ForgetResolution() => valueNode = null;

        /// <summary>
        /// When true, resolve <see cref="valueId"/> as an authored source id
        /// within the lexical receiver's cloned ownership graph. Absent and
        /// false retain exact-id reference semantics.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public bool? withProvenance;
    }

    /// <summary>Mirror of <c>INSPointerVariable</c>.</summary>
    public sealed class VariablePointer : Pointer
    {
        [Newtonsoft.Json.JsonIgnore] internal NeoScript.NeoScriptVariableBinding? runtimeBinding;
        // Layouts a read from this pointer walked through that do not declare it.
        [Newtonsoft.Json.JsonIgnore] internal NeoScript.NeoScriptScopeLayout[]? absentLayouts;
        public string variableId = null!;
    }

    /// <summary>
    /// Mirror of <c>INSPointerValue</c> — wraps an
    /// <see cref="Export.Value"/> literal expression.
    /// </summary>
    public sealed class ValuePointer : Pointer
    {
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public NeoScriptMethodGroupCache? cache;
        public Value value = null!;
        // Evaluator cache for a primitive literal, or for the entries of an
        // array literal of primitives (see NSGetterEvaluator).
        internal bool primitiveResolved;
        internal object? primitive;
        // A numeric primitive's value, so arithmetic reads it unboxed.
        internal bool primitiveIsNumber;
        internal double primitiveNumber;
        internal object?[]? primitiveEntries;
        // Evaluator cache for an array literal read only by a comparison.
        internal object? comparand;
        // Evaluator cache for a NeoDelegate or NSAction literal, parsed once
        // and copied per evaluation.
        internal object? valueTemplate;
        // A NeoDelegate literal's runtime type, when it names no type parameter.
        internal TypeBinding? closedDelegateType;
        // The last member target this literal bound, reused while its receiver
        // and type match (see NSGetterEvaluator.EvalMemberTargetLiteral).
        internal NeoScript.NSGetterEvaluator.BoundMemberTarget? boundMemberTarget;
    }

    /// <summary>Mirror of <c>INSPointerOperation</c>.</summary>
    public sealed class OperationPointer : Pointer
    {
        public Operation operation = null!;
    }

    /// <summary>Mirror of <c>INSPointerFunction</c>.</summary>
    public sealed class FunctionPointer : Pointer
    {
        public Function function = null!;
    }

    /// <summary>
    /// Class-owned stored member pointer. The stable member id is resolved
    /// against authored/Save/Session binding state at evaluation time.
    /// </summary>
    public sealed class StaticMemberPointer : Pointer, ISchemaResolutionSite
    {
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public TypeInfo? staticConstruction;
        public string memberId = null!;
        /// <summary>The schema resolution <see cref="binding"/> was resolved under.</summary>
        [JsonIgnore]
        internal object? bindingResolution;
        /// <summary>The runtime's binding of an unconstructed <see cref="memberId"/>.</summary>
        [JsonIgnore]
        internal NeoStaticBinding? binding;

        void ISchemaResolutionSite.ForgetResolution()
        {
            bindingResolution = null;
            binding = null;
        }
    }

    /// <summary>
    /// P67 §6 — mirror of <c>INSPointerVariant</c>. <see cref="variantId"/> is
    /// nullable by contract, not by omission: null is the reserved base
    /// selection (`&lt;Class&gt;.Variants.Base`), meaning the class itself with
    /// no variant applied.
    /// </summary>
    public sealed class VariantPointer : Pointer
    {
        public string classId = null!;
        public string? variantId;
        /// <summary>P68 §6 — a row bound by a plain Variant member.</summary>
        public string? rowValueId;
    }

    /// <summary>Mirror of <c>INSPointerKeyOf</c>.</summary>
    public sealed class KeyOfPointer : Pointer
    {
        public KeyOf keyOf = null!;
        /// <summary>
        /// Optional stable schema-member identity for a statically resolved
        /// Class/interface field read. Schema 11 emitters place this beside
        /// <see cref="keyOf"/> on the pointer variant, not inside the keyOf
        /// operand payload.
        /// </summary>
        public string? memberId;

        /// <summary>
        /// `true` when the source used optional chaining (`?.` /
        /// `?.[i]`). TS field is <c>optional?: boolean</c> — absent on
        /// the wire when not authored. Nullable here so callers can
        /// distinguish "explicitly false" from "absent" if needed;
        /// `null` is functionally equivalent to `false` for the
        /// evaluator.
        /// </summary>
        public bool? optional;
    }

    /// <summary>
    /// Mirror of <c>INSPointerListLiteral</c>. The TS-side variant uses
    /// the field name <c>entries</c> for the list of entry pointers;
    /// kept verbatim here.
    /// </summary>
    public sealed class ListLiteralPointer : Pointer
    {
        public CollectionTypeInfo typeInfo = null!;
        public Pointer[] entries = null!;
    }

    /// <summary>
    /// Mirror of <c>INSPointerDictLiteral</c>. The TS-side variant uses
    /// the field name <c>entries</c> for the list of {key, value}
    /// pairs; kept verbatim here. Per-variant deserialization (driven
    /// by the <see cref="Pointer.type"/> discriminator) means the
    /// <c>entries</c> field shape is unambiguous despite the name
    /// collision with {@link ListLiteralPointer}.
    /// </summary>
    public sealed class CollectionComparerPointer : Pointer
    {
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public bool? optional;
        public string op = null!;
        public Pointer? collection;
        public TypeInfo? elementType;
    }

    public sealed class DictLiteralPointer : Pointer
    {
        public EqualitySite? equality;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Pointer? capacity;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Pointer? copyFrom;
        public CollectionTypeInfo typeInfo = null!;
        public DictLiteralPair[] entries = Array.Empty<DictLiteralPair>();
        public bool ShouldSerializeentries() => capacity is null && copyFrom is null;
    }

    /// <summary>Mirror of <c>INSPointerForceUnwrap</c>.</summary>
    public sealed class ForceUnwrapPointer : Pointer
    {
        public Pointer pointer = null!;
    }

    /// <summary>
    /// Mirror of <c>INSPointerRowOf</c> (P112 §5.3). <see cref="place"/> is
    /// a member read, a static member, or a value id.
    /// </summary>
    public sealed class RowOfPointer : Pointer
    {
        public Pointer place = null!;

        /// <summary>For a value id, the declared target its row is fit-checked against.</summary>
        public TypeInfo? typeInfo;
    }

    /// <summary>Mirror of <c>INSPointerDeref</c> (P112 §5.3).</summary>
    public sealed class DerefPointer : Pointer
    {
        public Pointer pointer = null!;
    }

    /// <summary>Mirror of <c>INSPointerIsCheck</c>.</summary>
    public sealed class IsCheckPointer : Pointer
    {
        [JsonIgnore] internal readonly NeoScript.NSGetterEvaluator.TypeCheckSite site = new();
        [JsonIgnore] internal NeoScript.NeoScriptVariableBinding? runtimeBinding;
        public Pointer pointer = null!;
        public TypeInfo checkType = null!;
        public string? bindingId;
    }

    public static class CallReceiverKind
    {
        public const string Instance = "instance";
        public const string Static = "static";
    }

    /// <summary>
    /// Explicit receiver union shared by callGetter/callFunction. Instance
    /// calls carry a pointer; receiverless class-owned calls carry the stable
    /// callable member id. A null/fake this pointer is never used to encode
    /// static dispatch.
    /// </summary>
    public class CallReceiver
    {
        public string kind = null!;
        public Pointer? pointer;
        public string? memberId;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public TypeInfo? staticConstruction;

        public static CallReceiver Instance(Pointer pointer) => new()
        {
            kind = CallReceiverKind.Instance,
            pointer = pointer ?? throw new ArgumentNullException(nameof(pointer)),
        };

        public static CallReceiver Static(string memberId) => new()
        {
            kind = CallReceiverKind.Static,
            memberId = string.IsNullOrEmpty(memberId)
                ? throw new ArgumentException("A static call receiver requires a member id.", nameof(memberId))
                : memberId,
        };

        // Every call and getter read asks; a string compare each time
        // showed in the interpreter's profile. Keyed by the kind string
        // itself, so reassigning kind recomputes.
        [JsonIgnore] private string? classifiedKind;
        [JsonIgnore] private bool isStatic;
        [JsonIgnore] private bool isInstance;

        [JsonIgnore]
        public bool IsStatic
        {
            get
            {
                if (!ReferenceEquals(classifiedKind, kind))
                    Classify();
                return isStatic;
            }
        }

        [JsonIgnore]
        internal bool IsInstance
        {
            get
            {
                if (!ReferenceEquals(classifiedKind, kind))
                    Classify();
                return isInstance;
            }
        }

        private void Classify()
        {
            isStatic = kind == CallReceiverKind.Static;
            isInstance = kind == CallReceiverKind.Instance;
            classifiedKind = kind;
        }
    }

    /// <summary>A canonical interface member and its declaring construction.</summary>
    public sealed class InterfaceMemberRef
    {
        public string interfaceId = null!;
        public string memberId = null!;
        public Dictionary<string, TypeInfo>? arguments;
        /// <summary>The interface's runtime construction, when <see cref="arguments"/> names no type parameter.</summary>
        [JsonIgnore]
        internal TypeBinding? closedConstruction;
    }

    /// <summary>Evaluates ordered bindings and a result in a child expression scope.</summary>
    public sealed class LetPointer : Pointer
    {
        public Variable[] bindings = null!;
        public Pointer pointer = null!;
    }

    /// <summary>A primitive's C# member, selected by the compiler.</summary>
    public sealed class NeoScriptMethodGroupCache
    {
        public string owner = null!;
        public TypeInfo delegateType = null!;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public bool? method;
    }

    public sealed class PrimitiveMethodGroup
    {
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public NeoScriptMethodGroupCache? cache;
        public int parameterCount;
    }

    /// <summary>A CultureInfo or NumberFormatInfo constructor, member read or call.</summary>
    public sealed class GlobalizationMemberPointer : Pointer
    {
        public string owner = null!;
        public string member = null!;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Pointer? receiver;
        public Pointer[] args = null!;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public bool? optional;
    }

    public sealed class PrimitiveMemberPointer : Pointer
    {
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public PrimitiveMethodGroup? methodGroup;
        public TypeInfo primitive = null!;
        public string member = null!;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Pointer? receiver;
        public Pointer[] args = null!;
    }

    public sealed class TypeParameterStaticPointer : Pointer, ISchemaResolutionSite
    {
        public TypeInfo typeParameter = null!;
        public InterfaceMemberRef interfaceMember = null!;
        public TypeParameterStaticOperation operation = null!;
        /// <summary>The implementations this site resolved, one per frame type argument table.</summary>
        [JsonIgnore]
        internal NeoScript.NSGetterEvaluator.InterfaceSiteTarget? targets;

        void ISchemaResolutionSite.ForgetResolution()
        {
            targets = null;
        }
    }

    public sealed class TypeParameterStaticOperation
    {
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public NeoScriptMethodGroupCache? cache;
        public string kind = null!;
        public Pointer[]? args;
        public TypeInfo[]? typeArguments;
        public string? callSiteId;
        public TypeInfo? delegateType;
    }

    /// <summary>A persisted method identity bound to an evaluated receiver.</summary>
    public sealed class MemberTargetPointer : Pointer
    {
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public NeoScriptMethodGroupCache? cache;
        public TypeInfo? delegateType;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool direct;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public InterfaceMemberRef? interfaceMember;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public TypeInfo? staticConstruction;
        public TypeInfo[]? typeArguments;
        public string memberId = null!;
        public CallReceiver receiver = null!;
        /// <summary>The call site that resolves the bound member, built by the runtime.</summary>
        [JsonIgnore]
        internal CallFunctionPointer? callSite;
    }

    /// <summary>Mirror of <c>INSPointerCallGetter</c>.</summary>
    public sealed class CallGetterPointer : Pointer, ISchemaResolutionSite
    {
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public InterfaceMemberRef? interfaceMember;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public TypeInfo? staticConstruction;
        /// <summary>The written static construction's runtime type, when it names no type parameter.</summary>
        [JsonIgnore]
        internal TypeBinding? closedStaticConstruction;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool direct;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public TypeInfo[]? typeArguments;
        public string memberId = null!;
        public CallReceiver receiver = null!;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? dispatch;
        /// <summary>
        /// `true` when the source used `?.` chaining. TS field is
        /// <c>optional?: boolean</c> — absent on the wire when not
        /// authored. Nullable here; `null` is functionally equivalent
        /// to `false`.
        /// </summary>
        public bool? optional;
        /// <summary>The runtime's resolution of <see cref="memberId"/>'s schema placement.</summary>
        [JsonIgnore]
        internal NeoScript.NSGetterEvaluator.PlacementSite? placementSite;
        /// <summary>The runtime's schema entries for the placement's key, one per receiver Class.</summary>
        [JsonIgnore]
        internal NeoScript.NSGetterEvaluator.MemberSiteTarget? resolvedMembers;
        /// <summary>The runtime's resolution of the <see cref="memberId"/> member.</summary>
        [JsonIgnore]
        internal NeoScript.NSGetterEvaluator.GetterMemberSite? getterMemberSite;
        /// <summary>The implementations an interface read resolved, one per receiver type.</summary>
        [JsonIgnore]
        internal NeoScript.NSGetterEvaluator.InterfaceSiteTarget? interfaceTargets;
        /// <summary>
        /// This site's entry in the pure getter result table plus one; 0
        /// before it stores one, -1 once it read a getter that is not pure.
        /// </summary>
        [JsonIgnore]
        internal int pureResultSlot;

        void ISchemaResolutionSite.ForgetResolution()
        {
            placementSite = null;
            resolvedMembers = null;
            getterMemberSite = null;
            interfaceTargets = null;
            pureResultSlot = 0;
        }
    }

    /// <summary>Mirror of <c>INSPointerCoalesce</c>.</summary>
    public sealed class CoalescePointer : Pointer
    {
        public Pointer left = null!;
        public Pointer right = null!;
    }

    public sealed class SwitchExpressionPattern
    {
        public string kind = null!;
        public Value? constant;
        [JsonIgnore] internal ValuePointer? constantPointer;
        /// <summary>Set by a type pattern's first test; a constant pattern has none.</summary>
        [JsonIgnore] internal NeoScript.NSGetterEvaluator.TypeCheckSite? site;
        [JsonIgnore] internal NeoScript.NeoScriptVariableBinding? runtimeBinding;
        public TypeInfo? checkType;
        public string? bindingId;
    }

    public sealed class SwitchExpressionArm
    {
        public SwitchExpressionPattern pattern = null!;
        public Pointer? guard;
        public Pointer value = null!;
        /// <summary>What the arm binds before it runs; null until its first match checks.</summary>
        [JsonIgnore]
        internal NeoScript.NSGetterEvaluator.SwitchArmBindings? binds;
    }

    /// <summary>Mirror of <c>INSPointerSwitchExpression</c>.</summary>
    public sealed class SwitchExpressionPointer : Pointer
    {
        public TypeInfo selectorTypeInfo = null!;
        public Pointer selector = null!;
        public string selectorId = null!;
        public SwitchExpressionArm[] arms = null!;
        [JsonIgnore] internal NeoScript.NeoScriptVariableBinding? selectorBinding;
        internal bool checkedOptions;
        internal Dictionary<string, Pointer>? byOption;
    }

    /// <summary>
    /// Lazy conditional pointer. Only the selected result pointer is
    /// evaluated after the normalized boolean condition.
    /// </summary>
    public sealed class RangePointer : Pointer
    {
        public Pointer start = null!;
        public Pointer end = null!;
    }

    public sealed class SequenceConversionPointer : Pointer
    {
        public Pointer pointer = null!;
        public string operation = null!;
        public TypeInfo? collectionType;
        public TypeInfo elementType = null!;
        public bool optional;
        // A query wrapper a consumer that only reads it lends back after the
        // call, and whether it is lent (see NSGetterEvaluator.ContainsInConversion).
        internal object? scratchQuery;
        internal bool scratchQueryInUse;
    }

    public sealed class ConditionalPointer : Pointer
    {
        public Pointer condition = null!;
        public Pointer whenTrue = null!;
        public Pointer whenFalse = null!;
    }

    /// <summary>Constructs once and applies ordinary assignments in order.</summary>
    public sealed class ObjectInitializerPointer : Pointer, ISchemaResolutionSite
    {
        [JsonIgnore] internal NeoGeneratedTypesSupport.ResolvedSite? resolvedSite;
        void ISchemaResolutionSite.ForgetResolution() => resolvedSite = null;

        public Variable receiver = null!;
        public AssignInstruction[] assignments = null!;

        // The instruction sequence belongs to this loaded script. Each
        // execution still has its own receiver, locals and continuation.
        [JsonIgnore] internal Instruction[]? instructions;
    }

    /// <summary>
    /// Constructs a NeoDelegate closure. Capture pointers bind the trailing parameters.
    /// </summary>
    public sealed class DelegateClosurePointer : Pointer
    {
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? placement;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Pointer? target;
        public string? site;
        public DelegateTypeInfo typeInfo = null!;
        public FunctionWithReturnType action = null!;
        public Pointer[] captures = null!;
        public string? code;

        /// <summary>
        /// The captures whose declared type can hold a float or a decimal,
        /// whose closed types a closure keeps to write them (P127 §12.1).
        /// Computed on first evaluation.
        /// </summary>
        [JsonIgnore]
        internal int[]? storedNumberCaptures;

        /// <summary>
        /// Those captures' closed types, shared by every closure this pointer
        /// makes, when none of their declared types names a type parameter.
        /// Null when one does, so each closure closes its own.
        /// </summary>
        [JsonIgnore]
        internal TypeInfo?[]? closedCaptureTypes;
    }

    /// <summary>Mirror of <c>INSPointerToBool</c>.</summary>
    public sealed class ToBoolPointer : Pointer
    {
        public Pointer pointer = null!;
    }

    /// <summary>Mirror of <c>INSPointerStringify</c>.</summary>
    public sealed class StringifyPointer : Pointer
    {
        public Pointer pointer = null!;
        public TypeInfo sourceType = null!;
    }

    /// <summary>Changes a placed tile's class without constructing a target.</summary>
    [JsonConverter(typeof(PointerConverter))]
    public sealed class TileConvertPointer : Pointer
    {
        public Pointer receiverPointer = null!;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? targetClassId;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Pointer? targetPointer;
        public override string? callSiteId
        {
            get; set;
        }
    }

    /// <summary>
    /// General native-or-NeoScript callable pointer introduced by export
    /// the current callable contract. Exactly one of <see cref="memberId"/> and
    /// <see cref="memberKey"/> identifies the call target.
    /// </summary>
    [JsonConverter(typeof(PointerConverter))]
    public sealed class CallFunctionPointer : Pointer, ISchemaResolutionSite
    {
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public InterfaceMemberRef? interfaceMember;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public TypeInfo? staticConstruction;
        /// <summary>The written static construction's runtime type, when it names no type parameter.</summary>
        [JsonIgnore]
        internal TypeBinding? closedStaticConstruction;
        [JsonIgnore] internal TypeBinding? interfaceConstruction;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool direct;
        public string? memberId;
        public string? memberKey;
        public CallReceiver receiver = null!;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? dispatch;
        public Pointer[] args = null!;
        /// <summary>
        /// P110 §5. A generic callee's type arguments by position, defaults
        /// filled in. Null for a non-generic callee or a body compiled before
        /// the callee was generic.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public TypeInfo[]? typeArguments;
        public bool? optional;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? missingMemberFallback;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? effectControl;
        public override string? callSiteId
        {
            get; set;
        }
        /// <summary>The runtime's resolutions of this call site, one per receiver Class.</summary>
        [JsonIgnore]
        internal NeoScript.NSGetterEvaluator.CallSiteTarget? resolvedTargets;
        /// <summary>The site's last target its chain could not keep.</summary>
        [JsonIgnore]
        internal NeoScript.NSGetterEvaluator.CallSiteTarget? uncachedTarget;

        /// <summary>P110 §5. This site's generic bindings, newest first.</summary>
        [JsonIgnore]
        internal NeoBoundNSFunctionSignature? BoundSignatures;

        /// <summary>
        /// #2395. The parameters of the declaration this site binds to
        /// statically, whose defaults complete a short call, and the schema
        /// resolution they were read under.
        /// </summary>
        [JsonIgnore]
        internal FunctionArgumentTypeInfo[]? staticCalleeArguments;
        [JsonIgnore]
        internal object? staticCalleeResolution;

        /// <summary>The implementations an interface call resolved, one per receiver type.</summary>
        [JsonIgnore]
        internal NeoScript.NSGetterEvaluator.InterfaceSiteTarget? interfaceTargets;

        void ISchemaResolutionSite.ForgetResolution()
        {
            resolvedTargets = null;
            uncachedTarget = null;
            BoundSignatures = null;
            interfaceTargets = null;
        }
        // 0 until checked, then 1 for concrete type arguments, 2 for forwarded.
        [JsonIgnore]
        private int typeArgumentsForwardState;

        /// <summary>Whether <see cref="typeArguments"/> names the caller's own type parameters.</summary>
        [JsonIgnore]
        internal bool TypeArgumentsForward
        {
            get
            {
                if (typeArgumentsForwardState == 0)
                {
                    bool forwards = typeArguments is not null
                        && NeoScript.NeoFunctionTypeArguments.Forwards(typeArguments);
                    typeArgumentsForwardState = forwards ? 2 : 1;
                }
                return typeArgumentsForwardState == 2;
            }
        }
        /// <summary>This call site's argument buffer; see <see cref="NeoScript.NSGetterEvaluator.RentArguments"/>.</summary>
        [JsonIgnore]
        internal object?[]? argumentBuffer;
        /// <summary>Whether a call holds <see cref="argumentBuffer"/>.</summary>
        [JsonIgnore]
        internal bool argumentBufferInUse;
    }

    /// <summary>
    /// Invokes a delegate value resolved at runtime. Unlike
    /// <see cref="CallFunctionPointer"/>, the callable itself is a pointer.
    /// </summary>
    public sealed class CallDelegatePointer : Pointer
    {
        public Pointer @delegate = null!;
        public Pointer[] args = null!;
        public bool? optional;
        public override string? callSiteId
        {
            get; set;
        }
    }

    /// <summary>
    /// Fires every listener of an NSAction value (P62 §3.1). Mirrors
    /// <c>INSPointerCallAction</c>. Unlike <see cref="CallDelegatePointer"/>
    /// there is no <c>optional</c> field: an action is never nullable, so
    /// <c>?.</c> invocation cannot arise, and an empty listener set is a
    /// successful no-op rather than a null-target throw.
    /// </summary>
    public sealed class CallActionPointer : Pointer
    {
        public Pointer action = null!;
        public Pointer[] args = null!;
        public override string? callSiteId
        {
            get; set;
        }
    }

    public sealed class FunctionErrorCheckPointer : Pointer
    {
        public CallFunctionPointer call = null!;
        public string mode = null!;
    }

    /// <summary>
    /// P127 §1.2. Converts the operand to <c>object</c>, <c>ValueType</c>,
    /// <c>Enum</c> or an interface: a box of the operand closed at
    /// <see cref="sourceType"/>, or the operand itself when it is already a
    /// row, a box or a <c>Type</c>.
    /// </summary>
    public sealed class BoxPointer : Pointer
    {
        public Pointer pointer = null!;
        public TypeInfo sourceType = null!;
    }

    /// <summary>The <see cref="CastPointer.mode"/> values.</summary>
    public static class CastModeKind
    {
        public const string Cast = "cast";
        public const string As = "as";
    }

    /// <summary>
    /// P127 §4.1. Unboxing, a downcast, an interface cast, or a cast to or
    /// from a type parameter; <c>as</c> when <see cref="mode"/> is
    /// <see cref="CastModeKind.As"/>. Never numeric (see <see cref="ConvertPointer"/>).
    /// </summary>
    public sealed class CastPointer : Pointer
    {
        public Pointer pointer = null!;
        public TypeInfo sourceType = null!;
        public TypeInfo targetType = null!;
        /// <summary>One of <see cref="CastModeKind"/>.</summary>
        public string mode = null!;
    }

    /// <summary>P127 §3.3. An explicit conversion between int, float, decimal and enums.</summary>
    public sealed class ConvertPointer : Pointer
    {
        public Pointer pointer = null!;
        public TypeInfo sourceType = null!;
        public TypeInfo targetType = null!;
        /// <summary>TS-side <c>checked?: true</c>; <c>checked</c> is a C# keyword.</summary>
        [JsonProperty("checked", NullValueHandling = NullValueHandling.Ignore)]
        public bool? isChecked;
    }

    /// <summary>P127 §4.1. <c>default</c> of a type naming a type parameter; closed defaults fold to values.</summary>
    public sealed class DefaultPointer : Pointer
    {
        public TypeInfo typeInfo = null!;
    }

    /// <summary>
    /// The definition <c>typeof(List&lt;&gt;)</c> or <c>typeof(Box&lt;,&gt;)</c>
    /// names: a class, an interface, or a built-in head with its arity.
    /// </summary>
    public sealed class TypeOfDefinition
    {
        public MemberKind type;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? classId;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? interfaceId;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public int? arity;

        internal TypeDefinition ToDefinition() => new TypeDefinition(type, classId, interfaceId, arity);
    }

    /// <summary>P127 §2. <c>typeof</c> of a type, closed over the frame, or of a definition.</summary>
    public sealed class TypeOfPointer : Pointer
    {
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public TypeInfo? typeInfo;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public TypeOfDefinition? definition;
    }

    /// <summary>P127 §1.2. <c>new object()</c>: a fresh identity box.</summary>
    public sealed class NewObjectPointer : Pointer
    {
    }

    /// <summary>
    /// P127 §4.4. A value-producing <c>++</c> or <c>--</c>: runs
    /// <see cref="assign"/> in the current scope, then reads
    /// <see cref="result"/>, one of its bindings, in that scope.
    /// </summary>
    public sealed class IncrementPointer : Pointer
    {
        public AssignInstruction assign = null!;
        public Pointer result = null!;
        // The assignment then a return of the result, built once.
        [JsonIgnore] internal Instruction[]? instructions;
        // The type of the binding the result reads.
        [JsonIgnore] internal TypeInfo? resultType;
    }

    /// <summary>P127 §4.3. A caller's writable location, captured without reading it.</summary>
    public sealed class OutPointer : Pointer
    {
        public WriteTarget? target;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public int[]? tuplePath;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Variable[]? bindings;
    }

    /// <summary>The <see cref="FormatPointer.mode"/> values.</summary>
    public static class FormatModeKind
    {
        public const string Interpolation = "interpolation";
        public const string Concatenation = "concatenation";
    }

    /// <summary>
    /// P127 §4.6. An interpolation hole or a string concatenation operand as
    /// text: a hole formats a built-in <c>IFormattable</c> with
    /// <see cref="format"/>, anything else calls <c>ToString()</c>, and
    /// <see cref="alignment"/> pads the result.
    /// </summary>
    public sealed class FormatPointer : Pointer
    {
        public Pointer pointer = null!;
        public TypeInfo sourceType = null!;
        /// <summary>One of <see cref="FormatModeKind"/>.</summary>
        public string mode = null!;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public int? alignment;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? format;
        // Evaluator cache: 0 unread, 1 interpolation, 2 concatenation, 3 another mode.
        internal byte modeCode;
    }

    /// <summary>The <see cref="ObjectMemberPointer.member"/> values.</summary>
    public static class ObjectMemberKind
    {
        public new const string GetType = "GetType";
        public new const string Equals = "Equals";
        public new const string GetHashCode = "GetHashCode";
        public new const string ToString = "ToString";
        public new const string ReferenceEquals = "ReferenceEquals";
        /// <summary><c>object.Equals(a, b)</c>.</summary>
        public const string StaticEquals = "StaticEquals";
        /// <summary>An enum value's localized option text (§8.6).</summary>
        public const string Text = "Text";
    }

    /// <summary>
    /// P127 §1.1. An <c>object</c> member reached through a receiver whose
    /// static type declares no member of that name. <see cref="receiver"/>
    /// is absent for the two statics.
    /// </summary>
    public sealed class ObjectMemberPointer : Pointer
    {
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? dispatch;
        /// <summary>One of <see cref="ObjectMemberKind"/>.</summary>
        public string member = null!;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Pointer? receiver;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public TypeInfo? receiverType;
        public Pointer[] args = null!;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public bool? optional;
    }

    /// <summary>The <see cref="TypeMemberPointer.member"/> values.</summary>
    public static class TypeMemberKind
    {
        public const string Name = "Name";
        public const string Namespace = "Namespace";
        public const string FullName = "FullName";
        public const string BaseType = "BaseType";
        public const string GetInterfaces = "GetInterfaces";
        public const string IsAssignableFrom = "IsAssignableFrom";
        public const string IsInstanceOfType = "IsInstanceOfType";
        public const string IsSubclassOf = "IsSubclassOf";
        public const string IsClass = "IsClass";
        public const string IsInterface = "IsInterface";
        public const string IsEnum = "IsEnum";
        public const string IsValueType = "IsValueType";
        public const string IsPrimitive = "IsPrimitive";
        public const string IsAbstract = "IsAbstract";
        public const string IsSealed = "IsSealed";
        public const string IsGenericType = "IsGenericType";
        public const string IsGenericTypeDefinition = "IsGenericTypeDefinition";
        public const string GenericTypeArguments = "GenericTypeArguments";
        public const string GetGenericTypeDefinition = "GetGenericTypeDefinition";
        public const string IsGenericParameter = "IsGenericParameter";
        public const string GenericParameterPosition = "GenericParameterPosition";
        public const string ContainsGenericParameters = "ContainsGenericParameters";
    }

    /// <summary>
    /// P127 §2. A member of a <c>Type</c> value; <c>Equals</c>,
    /// <c>GetHashCode</c> and <c>ToString</c> are <see cref="ObjectMemberPointer"/>s.
    /// </summary>
    public sealed class TypeMemberPointer : Pointer
    {
        /// <summary>One of <see cref="TypeMemberKind"/>.</summary>
        public string member = null!;
        public Pointer receiver = null!;
        public Pointer[] args = null!;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public bool? optional;
    }

    public class PointerConverter : DiscriminatedConverter<Pointer>
    {
        protected override Type? ResolveSubclass(JToken discriminator)
        {
            switch (discriminator.Value<string>())
            {
                case PointerKind.CollectionComparer:
                    return typeof(CollectionComparerPointer);
                case "typeParameterStatic":
                    return typeof(TypeParameterStaticPointer);
                case PointerKind.Reference:
                    return typeof(ReferencePointer);
                case PointerKind.Variable:
                    return typeof(VariablePointer);
                case PointerKind.Value:
                    return typeof(ValuePointer);
                case PointerKind.Operation:
                    return typeof(OperationPointer);
                case PointerKind.Function:
                    return typeof(FunctionPointer);
                case PointerKind.KeyOf:
                    return typeof(KeyOfPointer);
                case PointerKind.ListLiteral:
                    return typeof(ListLiteralPointer);
                case PointerKind.DictLiteral:
                    return typeof(DictLiteralPointer);
                case PointerKind.ForceUnwrap:
                    return typeof(ForceUnwrapPointer);
                case PointerKind.IsCheck:
                    return typeof(IsCheckPointer);
                case PointerKind.CallGetter:
                    return typeof(CallGetterPointer);
                case PointerKind.MemberTarget:
                    return typeof(MemberTargetPointer);
                case PointerKind.Coalesce:
                    return typeof(CoalescePointer);
                case PointerKind.SwitchExpression:
                    return typeof(SwitchExpressionPointer);
                case PointerKind.Range:
                    return typeof(RangePointer);
                case PointerKind.SequenceConversion:
                    return typeof(SequenceConversionPointer);
                case PointerKind.Conditional:
                    return typeof(ConditionalPointer);
                case PointerKind.ObjectInitializer:
                    return typeof(ObjectInitializerPointer);
                case PointerKind.DelegateClosure:
                    return typeof(DelegateClosurePointer);
                case PointerKind.ToBool:
                    return typeof(ToBoolPointer);
                case PointerKind.Stringify:
                    return typeof(StringifyPointer);
                case PointerKind.CallFunction:
                    return typeof(CallFunctionPointer);
                case PointerKind.TileConvert:
                    return typeof(TileConvertPointer);
                case PointerKind.CallDelegate:
                    return typeof(CallDelegatePointer);
                case PointerKind.CallAction:
                    return typeof(CallActionPointer);
                case PointerKind.FunctionErrorCheck:
                    return typeof(FunctionErrorCheckPointer);
                case PointerKind.StaticMember:
                    return typeof(StaticMemberPointer);
                case PointerKind.Variant:
                    return typeof(VariantPointer);
                case PointerKind.RowOf:
                    return typeof(RowOfPointer);
                case PointerKind.Deref:
                    return typeof(DerefPointer);
                case PointerKind.Box:
                    return typeof(BoxPointer);
                case PointerKind.Cast:
                    return typeof(CastPointer);
                case PointerKind.Convert:
                    return typeof(ConvertPointer);
                case PointerKind.Default:
                    return typeof(DefaultPointer);
                case PointerKind.TypeOf:
                    return typeof(TypeOfPointer);
                case PointerKind.ObjectMember:
                    return typeof(ObjectMemberPointer);
                case PointerKind.TypeMember:
                    return typeof(TypeMemberPointer);
                case PointerKind.NewObject:
                    return typeof(NewObjectPointer);
                case PointerKind.Increment:
                    return typeof(IncrementPointer);
                case PointerKind.Format:
                    return typeof(FormatPointer);
                case PointerKind.Out:
                    return typeof(OutPointer);
                case PointerKind.Let:
                    return typeof(LetPointer);
                case PointerKind.PrimitiveMember:
                    return typeof(PrimitiveMemberPointer);
                case PointerKind.GlobalizationMember:
                    return typeof(GlobalizationMemberPointer);
                default:
                    return null;
            }
        }

        protected override void ValidateObject(JObject obj, Type concrete)
        {
            JToken? cache = obj["cache"] ?? (obj["operation"] as JObject)?["cache"] ?? (obj["methodGroup"] as JObject)?["cache"];
            if (cache is not null && (cache is not JObject descriptor
                || descriptor.Count != 2 + (descriptor.Property("method") is null ? 0 : 1)
                || descriptor["owner"]?.Type != JTokenType.String || string.IsNullOrWhiteSpace(descriptor.Value<string>("owner"))
                || descriptor["delegateType"] is not JObject cacheType || cacheType.Value<int?>("type") != (int)MemberKind.NSDelegate
                || descriptor.Property("method") is not null && (descriptor["method"]?.Type != JTokenType.Boolean || descriptor.Value<bool>("method") != true)))
                throw new JsonSerializationException("Method-group cache requires owner, delegateType and optional method: true.");

            if (concrete == typeof(DictLiteralPointer))
            {
                bool capacity = obj.Property("capacity") is not null;
                bool copy = obj.Property("copyFrom") is not null;
                if (capacity && copy || (capacity || copy) && obj.Property("entries") is not null)
                    throw new JsonSerializationException("dictLiteral capacity/copyFrom are exclusive and cannot accompany entries.");
                if (capacity && obj["capacity"] is not JObject || copy && obj["copyFrom"] is not JObject)
                    throw new JsonSerializationException("dictLiteral capacity/copyFrom must be pointers.");
                return;
            }
            if (concrete == typeof(LetPointer))
            {
                if (obj["bindings"] is not JArray bindings)
                    throw new JsonSerializationException("LetPointer requires a bindings array.");
                foreach (JToken token in bindings)
                {
                    if (token is not JObject binding || !HasNonEmptyString(binding, "id"))
                        throw new JsonSerializationException("LetPointer requires a binding id.");
                    if (binding["typeInfo"] is not JObject)
                        throw new JsonSerializationException("LetPointer requires a binding type.");
                    if (binding["pointer"] is not JObject)
                        throw new JsonSerializationException("LetPointer requires a binding pointer.");
                }
                if (obj["pointer"] is not JObject)
                    throw new JsonSerializationException("LetPointer requires a result pointer.");
                return;
            }
            if (concrete == typeof(CollectionComparerPointer))
            {
                string? op = obj.Value<string>("op");
                if (op == "Comparer" && obj["collection"] is JObject
                    || op == "CreateSetComparer" && obj["elementType"] is JObject)
                    return;
                throw new JsonSerializationException("CollectionComparerPointer requires Comparer with collection or CreateSetComparer with elementType.");
            }
            if (concrete == typeof(GlobalizationMemberPointer))
            {
                if (!NeoScript.NSGetterEvaluator.IsGlobalizationMember(obj.Value<string>("owner"), obj.Value<string>("member")))
                    throw new JsonSerializationException("GlobalizationMemberPointer requires a known owner and member.");
                if (obj["args"] is not JArray)
                    throw new JsonSerializationException("GlobalizationMemberPointer requires arguments.");
                if (obj.Property("receiver") is not null && obj["receiver"] is not JObject)
                    throw new JsonSerializationException("GlobalizationMemberPointer receiver must be a pointer.");
                if (obj["optional"] is { } optional && (optional.Type != JTokenType.Boolean || optional.Value<bool>() != true))
                    throw new JsonSerializationException("GlobalizationMemberPointer optional must be true when present.");
                return;
            }
            if (concrete == typeof(PrimitiveMemberPointer))
            {
                if (obj["primitive"] is not JObject)
                    throw new JsonSerializationException("PrimitiveMemberPointer requires a primitive type.");
                if (!HasNonEmptyString(obj, "member") || !NeoPrimitiveIntrinsics.IsMember(obj.Value<string>("member")!))
                    throw new JsonSerializationException("PrimitiveMemberPointer requires a known primitive member.");
                if (obj.Property("methodGroup") is not null
                    && (obj["methodGroup"] is not JObject group || group.Count != 1 + (group.Property("cache") is null ? 0 : 1)
                        || group["parameterCount"]?.Type != JTokenType.Integer || group.Value<int>("parameterCount") < 0
                        || obj.Property("receiver") is not null || obj["args"] is not JArray { Count: 0 }))
                    throw new JsonSerializationException("Primitive member methodGroup requires only parameterCount, no receiver and empty args.");
                if (obj["args"] is not JArray)
                    throw new JsonSerializationException("PrimitiveMemberPointer requires arguments.");
                return;
            }
            if (concrete == typeof(ObjectMemberPointer) && obj["dispatch"] is { } dispatch && dispatch.Value<string>() != "base")
                throw new JsonSerializationException("ObjectMemberPointer dispatch must be 'base'.");
            if (obj["interfaceMember"] is not null)
                ValidateInterfaceReference(obj);
            if (obj["direct"] is { } direct && direct.Type != JTokenType.Boolean)
                throw new JsonSerializationException("Callable pointer 'direct' must be a boolean.");
            if (concrete == typeof(TypeParameterStaticPointer))
            {
                ValidateInterfaceReference(obj);
                if (obj["typeParameter"] is not JObject parameter)
                    throw new JsonSerializationException("TypeParameterStaticPointer requires a type parameter or primitive type.");
                if ((MemberKind?)parameter.Value<int?>("type") is not (MemberKind.Generic or MemberKind.Int or MemberKind.Float or MemberKind.Decimal or MemberKind.Bool or MemberKind.String))
                    throw new JsonSerializationException("TypeParameterStaticPointer requires a type parameter or primitive type.");
                if (obj["operation"] is not JObject operation || operation.Value<string>("kind") is not ("call" or "get" or "methodGroup"))
                    throw new JsonSerializationException("TypeParameterStaticPointer has an invalid operation.");
                if (operation.Value<string>("kind") == "call" && (operation["args"] is not JArray || !HasNonEmptyString(operation, "callSiteId")))
                    throw new JsonSerializationException("A static parameter call requires arguments and a callSiteId.");
                if (operation.Value<string>("kind") == "methodGroup" && operation["delegateType"] is not JObject)
                    throw new JsonSerializationException("A static parameter method group requires a delegateType.");
                return;
            }
            if (concrete == typeof(MemberTargetPointer))
            {
                if (string.IsNullOrWhiteSpace(obj["memberId"]?.Value<string>()) && obj["interfaceMember"] is not JObject)
                    throw new JsonSerializationException("MemberTargetPointer requires a member id or interface member.");
                if (obj["receiver"] is not JObject receiver)
                    throw new JsonSerializationException("MemberTargetPointer requires a receiver.");
                string? kind = receiver["kind"]?.Value<string>();
                if (kind != CallReceiverKind.Static && kind != CallReceiverKind.Instance)
                    throw new JsonSerializationException("MemberTargetPointer has an invalid receiver kind.");
                if (kind == CallReceiverKind.Instance && receiver["pointer"] is not JObject)
                    throw new JsonSerializationException("MemberTargetPointer requires an instance receiver pointer.");
                return;
            }
            if (concrete == typeof(TileConvertPointer))
            {
                bool hasClass = obj["targetClassId"]?.Type == JTokenType.String
                    && !string.IsNullOrWhiteSpace(obj["targetClassId"]!.Value<string>());
                bool hasTarget = obj["targetPointer"]?.Type == JTokenType.Object;
                if (obj["receiverPointer"]?.Type != JTokenType.Object
                    || obj["callSiteId"]?.Type != JTokenType.String
                    || string.IsNullOrWhiteSpace(obj["callSiteId"]!.Value<string>())
                    || hasClass == hasTarget
                    || (hasClass && obj["targetPointer"] is not null)
                    || (hasTarget && obj["targetClassId"] is not null))
                    throw new JsonSerializationException(
                        "TileConvertPointer requires receiverPointer, callSiteId and exactly one targetClassId or targetPointer.");
                return;
            }
            if (concrete == typeof(ObjectInitializerPointer))
            {
                if (obj["receiver"] is not JObject receiver
                    || receiver["id"]?.Type != JTokenType.String
                    || string.IsNullOrWhiteSpace(receiver["id"]!.Value<string>())
                    || receiver["pointer"]?.Type != JTokenType.Object
                    || receiver["typeInfo"]?.Type != JTokenType.Object)
                    throw new JsonSerializationException("ObjectInitializerPointer requires a receiver variable.");
                if (obj["assignments"] is not JArray assignments)
                    throw new JsonSerializationException("ObjectInitializerPointer requires an assignments array.");
                foreach (JToken assignment in assignments)
                    if (assignment is not JObject instruction
                        || instruction["type"]?.Value<string>() != InstructionKind.Assign)
                        throw new JsonSerializationException("ObjectInitializerPointer entries must be assignment instructions.");
                return;
            }
            if (concrete == typeof(OutPointer))
            {
                if (obj.Property("target") is null || obj["target"]!.Type is not (JTokenType.Null or JTokenType.Object))
                    throw new JsonSerializationException("OutPointer requires a write target or null discard.");
                if (obj.Property("tuplePath") is not null)
                {
                    if (obj["tuplePath"] is not JArray { Count: > 0 } path)
                        throw new JsonSerializationException("OutPointer tuplePath requires a nonempty array of element indexes.");
                    JToken? type = obj["target"] is JObject target ? target["typeInfo"] : null;
                    foreach (JToken indexToken in path)
                    {
                        if (indexToken.Type != JTokenType.Integer
                            || type is not JObject tupleType || tupleType["type"]?.Value<int>() != (int)MemberKind.Tuple
                            || tupleType["elements"] is not JArray elements
                            || indexToken.Value<double>() < 0 || indexToken.Value<double>() >= elements.Count)
                            throw new JsonSerializationException("OutPointer tuplePath must name an element within its root tuple target.");
                        type = elements[indexToken.Value<int>()]?["typeInfo"];
                    }
                }
                return;
            }
            if (concrete == typeof(IncrementPointer))
            {
                if (obj["assign"] is not JObject assign)
                    throw new JsonSerializationException("IncrementPointer requires an assign instruction.");
                if (assign["type"]?.Value<string>() != InstructionKind.Assign)
                    throw new JsonSerializationException("IncrementPointer's assign must be an assignment instruction.");
                if (obj["result"] is not JObject)
                    throw new JsonSerializationException("IncrementPointer requires a result pointer.");
                return;
            }
            if (concrete == typeof(SwitchExpressionPointer))
            {
                if (obj["selectorTypeInfo"] is not JObject selectorType)
                    throw new JsonSerializationException("SwitchExpressionPointer requires selectorTypeInfo.");
                if (obj["selector"] is not JObject)
                    throw new JsonSerializationException("SwitchExpressionPointer requires a selector pointer.");
                if (string.IsNullOrEmpty(obj["selectorId"]?.Value<string>()))
                    throw new JsonSerializationException("SwitchExpressionPointer requires a selectorId.");
                if (obj["arms"] is not JArray arms || arms.Count == 0)
                    throw new JsonSerializationException("SwitchExpressionPointer requires nonempty arms.");
                foreach (JToken token in arms)
                {
                    if (token is not JObject arm || arm["value"] is not JObject)
                        throw new JsonSerializationException("Switch expression arm requires a result pointer.");
                    if (arm["guard"] != null && arm["guard"] is not JObject)
                        throw new JsonSerializationException("Switch expression guard must be a pointer.");
                    if (arm["pattern"] is not JObject pattern)
                        throw new JsonSerializationException("Switch expression arm requires a pattern.");
                    string? kind = pattern["kind"]?.Value<string>();
                    if (kind == "discard")
                        continue;
                    if (kind == "constant")
                    {
                        if (pattern["constant"] is not JObject constant)
                            throw new JsonSerializationException("Switch constant pattern requires a typed constant.");
                        if (!InstructionConverter.TryNormalizeSwitchLabel(constant, (MemberKind)selectorType["type"]!.Value<int>(), selectorType["required"]!.Value<bool>(), selectorType["enumId"]?.Value<string>(), out _))
                            throw new JsonSerializationException("Switch constant pattern is invalid for its selector type.");
                        continue;
                    }
                    if (kind != "type")
                        throw new JsonSerializationException("Unknown switch expression pattern kind.");
                    if (pattern["checkType"] is not JObject checkType)
                        throw new JsonSerializationException("Switch type pattern requires checkType.");
                    if (checkType["required"]?.Value<bool>() != true)
                        throw new JsonSerializationException("Switch type pattern must be non-nullable.");
                    if (pattern["bindingId"] != null && string.IsNullOrEmpty(pattern["bindingId"]?.Value<string>()))
                        throw new JsonSerializationException("Switch pattern bindingId must be nonempty.");
                }
                return;
            }
            if (concrete == typeof(ConditionalPointer))
            {
                foreach (string field in new[] { "condition", "whenTrue", "whenFalse" })
                {
                    if (obj[field]?.Type != JTokenType.Object)
                    {
                        throw new JsonSerializationException(
                            $"ConditionalPointer must contain a '{field}' pointer.");
                    }
                }
                return;
            }
            if (concrete == typeof(DelegateClosurePointer))
            {
                string? placement = obj.Value<string>("placement");
                if (obj.Property("placement") is not null && placement is not ("this" or "environment")
                    || (placement == "environment") != (obj.Property("target") is not null)
                    || obj.Property("target") is not null && obj["target"] is not JObject)
                    throw new JsonSerializationException("A closure requires target exactly for environment placement.");

                if (obj["action"]?["generator"] is { Type: not JTokenType.Null })
                    throw new JsonSerializationException("A delegate closure cannot be a generator.");
                if (obj["typeInfo"]?.Type != JTokenType.Object)
                {
                    throw new JsonSerializationException(
                        "DelegateClosurePointer must contain delegate 'typeInfo'.");
                }
                if (obj["action"]?.Type != JTokenType.Object)
                {
                    throw new JsonSerializationException(
                        "DelegateClosurePointer must contain an 'action' object.");
                }
                if (obj["captures"]?.Type != JTokenType.Array)
                {
                    throw new JsonSerializationException(
                        "DelegateClosurePointer must contain a 'captures' array.");
                }
                foreach (var capture in obj["captures"]!)
                    if (capture.Type != JTokenType.Object)
                    {
                        throw new JsonSerializationException(
                            "DelegateClosurePointer captures must be pointers.");
                    }
                if (obj["code"] is JToken code && code.Type != JTokenType.String)
                {
                    throw new JsonSerializationException(
                        "DelegateClosurePointer 'code' must be a string when present.");
                }
                if (obj["code"] is JToken codeValue
                    && string.IsNullOrEmpty(codeValue.Value<string>()))
                {
                    throw new JsonSerializationException(
                        "DelegateClosurePointer 'code' must be non-empty when present.");
                }
                return;
            }
            if (concrete == typeof(FunctionErrorCheckPointer))
            {
                if (obj["call"]?.Type != JTokenType.Object)
                {
                    throw new JsonSerializationException(
                        "FunctionErrorCheckPointer must contain a 'call' object.");
                }
                string? mode = obj["mode"]?.Type == JTokenType.String
                    ? obj["mode"]!.Value<string>()
                    : null;
                if (mode != FunctionErrorCheckKind.Throws
                    && mode != FunctionErrorCheckKind.DoesNotThrow)
                {
                    throw new JsonSerializationException(
                        "FunctionErrorCheckPointer 'mode' must be 'throws' or 'doesNotThrow'.");
                }
                return;
            }
            if (concrete == typeof(CallGetterPointer))
            {
                ValidateReceiver(obj);
                ValidateDispatch(obj);
                return;
            }
            if (concrete == typeof(CallDelegatePointer))
            {
                if (obj["delegate"]?.Type != JTokenType.Object)
                {
                    throw new JsonSerializationException(
                        "CallDelegatePointer must contain a 'delegate' pointer.");
                }
                if (obj["args"]?.Type != JTokenType.Array)
                {
                    throw new JsonSerializationException(
                        "CallDelegatePointer must contain an 'args' array.");
                }
                if (!HasNonEmptyString(obj, "callSiteId"))
                {
                    throw new JsonSerializationException(
                        "CallDelegatePointer must contain a non-empty 'callSiteId'.");
                }
                return;
            }
            if (concrete == typeof(CallActionPointer))
            {
                if (obj["action"]?.Type != JTokenType.Object)
                {
                    throw new JsonSerializationException(
                        "CallActionPointer must contain an 'action' pointer.");
                }
                if (obj["args"]?.Type != JTokenType.Array)
                {
                    throw new JsonSerializationException(
                        "CallActionPointer must contain an 'args' array.");
                }
                if (!HasNonEmptyString(obj, "callSiteId"))
                {
                    throw new JsonSerializationException(
                        "CallActionPointer must contain a non-empty 'callSiteId'.");
                }
                if (obj.Property("optional") is not null)
                {
                    throw new JsonSerializationException(
                        "CallActionPointer cannot contain 'optional'; an NSAction is never nullable.");
                }
                return;
            }
            if (concrete != typeof(CallFunctionPointer))
                return;

            bool hasMemberId = HasNonEmptyString(obj, "memberId");
            bool hasMemberKey = HasNonEmptyString(obj, "memberKey");
            bool hasInterfaceMember = obj["interfaceMember"] is JObject;
            if ((hasMemberId ? 1 : 0) + (hasMemberKey ? 1 : 0) + (hasInterfaceMember ? 1 : 0) != 1)
            {
                throw new JsonSerializationException(
                    hasMemberId
                        ? "CallFunctionPointer cannot contain both 'memberId' and 'memberKey'."
                        : "CallFunctionPointer must contain either 'memberId' or 'memberKey'.");
            }
            if (!HasNonEmptyString(obj, "callSiteId"))
            {
                throw new JsonSerializationException(
                    "CallFunctionPointer must contain a non-empty 'callSiteId'.");
            }
            ValidateReceiver(obj);
            ValidateDispatch(obj);
            if (obj["args"]?.Type != JTokenType.Array)
            {
                throw new JsonSerializationException(
                    "CallFunctionPointer must contain an 'args' array.");
            }
            if (obj.Property("effectControl") != null)
            {
                if (obj["effectControl"]?.ToString() is not ("Pause" or "Stop" or "Resume" or "Flush"))
                    throw new JsonSerializationException("Unknown effect control.");
                if (obj["receiver"]?["kind"]?.ToString() != "instance" || obj["args"]!.HasValues
                    || hasInterfaceMember || obj["dispatch"] != null || obj["typeArguments"] != null)
                    throw new JsonSerializationException("An effect control requires an instance function with no arguments.");
            }
            string? fallback = obj["missingMemberFallback"]?.Type == JTokenType.String
                ? obj["missingMemberFallback"]!.Value<string>()
                : null;
            if (obj.Property("missingMemberFallback") is not null
                && fallback != "valueEquality")
            {
                throw new JsonSerializationException(
                    "CallFunctionPointer 'missingMemberFallback' must be 'valueEquality' when present.");
            }
            if (fallback == "valueEquality")
            {
                if (!hasMemberKey)
                {
                    throw new JsonSerializationException(
                        "CallFunctionPointer value-equality fallback requires a memberKey call.");
                }
                if (obj["receiver"]?["kind"]?.Value<string>() != CallReceiverKind.Instance)
                {
                    throw new JsonSerializationException(
                        "CallFunctionPointer value-equality fallback requires an instance receiver.");
                }
                if (((JArray)obj["args"]!).Count != 1)
                {
                    throw new JsonSerializationException(
                        "CallFunctionPointer value-equality fallback requires exactly one argument.");
                }
            }
        }

        private static void ValidateInterfaceReference(JObject obj)
        {
            if (obj["interfaceMember"] is not JObject reference || !HasNonEmptyString(reference, "interfaceId") || !HasNonEmptyString(reference, "memberId"))
                throw new JsonSerializationException("An interface member reference requires interfaceId and memberId.");
            if (reference["arguments"] is { } arguments && arguments is not JObject)
                throw new JsonSerializationException("Interface member arguments must be an object.");
            if (HasNonEmptyString(obj, "memberId") || HasNonEmptyString(obj, "memberKey"))
                throw new JsonSerializationException("An interface member reference cannot also name a class member.");
        }

        private static void ValidateDispatch(JObject obj)
        {
            if (obj.Property("dispatch") is null)
                return;
            if (obj["dispatch"]?.Type != JTokenType.String || obj["dispatch"]!.Value<string>() != "base")
                throw new JsonSerializationException("Callable pointer 'dispatch' must be 'base' when present.");
            if (obj["receiver"]?["kind"]?.Value<string>() != CallReceiverKind.Instance)
                throw new JsonSerializationException("Base dispatch requires an instance receiver.");
            if (!HasNonEmptyString(obj, "memberId"))
                throw new JsonSerializationException("Base dispatch requires an explicit memberId.");
            if (obj.Property("memberKey") is not null)
                throw new JsonSerializationException("Base dispatch cannot contain memberKey.");
        }

        private static void ValidateReceiver(JObject obj)
        {
            if (obj["receiver"] is not JObject receiver)
            {
                throw new JsonSerializationException(
                    "Callable pointer must contain a 'receiver' object.");
            }
            string? kind = receiver["kind"]?.Type == JTokenType.String
                ? receiver["kind"]!.Value<string>()
                : null;
            if (kind == CallReceiverKind.Instance)
            {
                if (receiver["pointer"]?.Type != JTokenType.Object)
                {
                    throw new JsonSerializationException(
                        "Instance call receiver must contain a 'pointer' object.");
                }
                if (HasNonEmptyString(receiver, "memberId"))
                {
                    throw new JsonSerializationException(
                        "Instance call receiver cannot contain 'memberId'.");
                }
                return;
            }
            if (kind == CallReceiverKind.Static)
            {
                if (!HasNonEmptyString(receiver, "memberId"))
                {
                    throw new JsonSerializationException(
                        "Static call receiver must contain a non-empty 'memberId'.");
                }
                if (receiver["pointer"] is not null)
                {
                    throw new JsonSerializationException(
                        "Static call receiver cannot contain 'pointer'.");
                }
                return;
            }
            throw new JsonSerializationException(
                "Call receiver 'kind' must be 'instance' or 'static'.");
        }

        private static bool HasNonEmptyString(JObject obj, string propertyName)
        {
            var token = obj[propertyName];
            return token?.Type == JTokenType.String
                && !string.IsNullOrEmpty(token.Value<string>());
        }
    }
}
