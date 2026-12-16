// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using NeoCompose.Runtime.NeoScript;
using System.Runtime.CompilerServices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NeoCompose.Runtime.Json
{
    /// <summary>
    /// Abstract base for the TS-side <c>TNSInstruction</c>
    /// discriminated union. Four variants:
    /// <see cref="VariableInstruction"/>, <see cref="IfInstruction"/>,
    /// <see cref="ReturnInstruction"/>, <see cref="ThrowInstruction"/>.
    /// Newtonsoft dispatches on the string <see cref="type"/> via
    /// {@link InstructionConverter}.
    /// </summary>
    [JsonConverter(typeof(InstructionConverter))]
    public abstract class Instruction
    {
        /// <summary>One of <see cref="InstructionKind"/>.</summary>
        public string type = null!;
        public NeoScriptSourcePosition? source;
        public bool yields;

        /// <summary>
        /// The interpreter's dispatch key: a jump table, where a switch on
        /// the instruction's type tests each case's type in turn.
        /// </summary>
        internal readonly InstructionCode code;

        private protected Instruction(InstructionCode code)
        {
            this.code = code;
        }

        // 0 until first use, then 1 when the instruction cannot call and 2 when it can.
        private byte mayCall;

        /// <summary>
        /// Whether the instruction may call a Function or run an object
        /// initializer: the only expressions that use a frame's expression
        /// handlers or suspend it.
        /// </summary>
        internal bool MayCall
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => mayCall != 0 ? mayCall == 2 : ComputeMayCall();
        }

        private bool ComputeMayCall()
        {
            bool calls = NeoScript.NeoScriptIrWalker.MayCall(this);
            mayCall = calls ? (byte)2 : (byte)1;
            return calls;
        }
    }

    internal enum InstructionCode : byte
    {
        Debug,
        Variable,
        If,
        Return,
        YieldReturn,
        YieldBreak,
        Throw,
        Rethrow,
        Assign,
        CollectionCall,
        FunctionCall,
        While,
        For,
        ForEach,
        Break,
        Continue,
        Switch,
        Try,
        ActionListener,
        ChangeListener,
    }

    /// <summary>
    /// Local variable declaration. Mirrors TS-side
    /// <c>INSInstructionVariable</c>.
    /// </summary>
    public sealed class DebugInstruction : Instruction
    {
        public DebugInstruction() : base(InstructionCode.Debug) { }
        public NeoScriptDebugSeverity severity;
        public Pointer message = null!;
        public TypeInfo messageType = null!;
        public Pointer? condition;
    }

    public sealed class VariableInstruction : Instruction
    {
        public VariableInstruction()
            : base(InstructionCode.Variable)
        {
        }

        public Variable variable = null!;
        // Evaluator cache: whether this declares a vector local from a vector
        // constructor or operation (1) or a tuple local from a tuple literal
        // (2), 0 until resolved, -1 for neither.
        internal sbyte vectorLane;
    }

    /// <summary>
    /// Mirror of <c>INSInstructionIfBranch</c>. The TS-side field
    /// <c>else</c> is a C# reserved word; <see cref="JsonPropertyAttribute"/>
    /// keeps the wire form unchanged while exposing it under
    /// <see cref="elseInstructions"/> on the C# side. The TS field is
    /// <c>else?: TNSInstructions | null</c> — nullable here.
    /// </summary>
    public sealed class IfInstruction : Instruction
    {
        public IfInstruction()
            : base(InstructionCode.If)
        {
        }

        public ConditionalBranch[] branches = null!;

        [JsonProperty("else")]
        public Instruction[]? elseInstructions;
    }

    /// <summary>
    /// Mirror of <c>INSInstructionReturn</c>. The TS-side
    /// <c>pointer</c> field is <c>TNSPointer | null</c> — <c>null</c>
    /// represents a bare <c>return;</c>. Newtonsoft passes JSON
    /// <c>null</c> through to a C# <c>null</c> reference, so callers
    /// can distinguish "bare return" from "return X" by checking
    /// whether <see cref="pointer"/> is null.
    /// </summary>
    public sealed class ReturnInstruction : Instruction
    {
        public ReturnInstruction()
            : base(InstructionCode.Return)
        {
        }

        public Pointer? pointer;
    }

    /// <summary>
    /// Mirror of <c>INSInstructionThrow</c>. The TS-side
    /// <c>pointer</c> is the message to surface as the cell's error
    /// string at runtime — required, never null.
    /// </summary>
    public sealed class YieldReturnInstruction : Instruction
    {
        public YieldReturnInstruction() : base(InstructionCode.YieldReturn) { }
        public Pointer pointer = null!;
    }

    public sealed class YieldBreakInstruction : Instruction
    {
        public YieldBreakInstruction() : base(InstructionCode.YieldBreak) { }
    }

    public sealed class ThrowInstruction : Instruction
    {
        public ThrowInstruction()
            : base(InstructionCode.Throw)
        {
        }

        public Pointer pointer = null!;
    }

    /// <summary>
    /// Mirror of <c>INSInstructionAssign</c>. The TS-side
    /// <c>operator</c> field is a C# keyword; expose it as
    /// <see cref="operatorValue"/> while keeping the wire name stable.
    /// </summary>
    public sealed class AssignInstruction : Instruction
    {
        public AssignInstruction()
            : base(InstructionCode.Assign)
        {
        }

        /// <summary>Evaluate once, in order, before the assignment value and target.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Variable[]? bindings;
        public WriteTarget target = null!;
        [JsonProperty("operator")]
        public string operatorValue = null!;
        public Pointer pointer = null!;
        // Evaluator cache: whether this adds a whole literal to its own Int
        // local, as i++ does. 0 until resolved, then 1 or -1.
        internal sbyte step;
        internal long stepBy;
        // Evaluator cache: the text literal this appends to its own String
        // local, as s += "a" does. Null for any other assignment.
        internal string? appendText;
        // Evaluator cache: whether this applies a number operation to its own
        // number local and another local or a number literal, as s += n
        // does. 0 until resolved, then 1 or -1.
        internal sbyte compound;
        // Evaluator cache: whether this assigns its vector local a vector
        // constructor or operation. 0 until resolved, then 1 or -1.
        internal sbyte vectorLane;
    }

    /// <summary>Mirror of <c>INSInstructionCollectionCall</c>.</summary>
    public sealed class CollectionCallInstruction : Instruction
    {
        public CollectionCallInstruction()
            : base(InstructionCode.CollectionCall)
        {
        }

        public WriteTarget target = null!;
        /// <summary>One of <see cref="CollectionMutationKind"/>.</summary>
        public string mutation = null!;
        public Pointer[] args = null!;
        public FunctionWithReturnType? comparison;
        public EqualitySite? equality;
        public OrderingSite? ordering;
        public Pointer? index;
        public Pointer? count;
        public string? keyType;
        /// <summary>
        /// Set on <c>Add</c>/<c>Remove</c> of Class, interface, or collection
        /// entries: entries compare by identity (see <see cref="Condition.reference"/>).
        /// </summary>
        public bool reference;
    }

    public sealed class FunctionCallInstruction : Instruction
    {
        public FunctionCallInstruction()
            : base(InstructionCode.FunctionCall)
        {
        }

        public Pointer call = null!;
    }

    /// <summary>Loop-local binding metadata shared by loop instructions.</summary>
    public class LoopBinding
    {
        public string id = null!;
        public TypeInfo typeInfo = null!;
        [JsonProperty("readonly")]
        public bool isReadonly;
        public string? writability;
        [JsonIgnore] internal NeoScript.NeoScriptVariableBinding? runtimeBinding;
    }

    public class WhileInstruction : Instruction
    {
        public WhileInstruction()
            : base(InstructionCode.While)
        {
        }

        [JsonIgnore]
        internal NeoScript.NeoScriptScopeLayout? bodyLayout;
        /// <summary>The executor's loop state from the last run that completed, reused by the next.</summary>
        [JsonIgnore]
        internal object? idleState;
        public BooleanExpression condition = null!;
        public Instruction[] instructions = null!;
    }

    public class DoWhileInstruction : WhileInstruction
    {
    }

    /// <summary>Mirror of the P50 <c>for</c> instruction.</summary>
    public sealed class ForInstruction : Instruction
    {
        public ForInstruction()
            : base(InstructionCode.For)
        {
        }

        [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
        public string? rangeEndId;
        public Variable initializer = null!;
        public BooleanExpression condition = null!;
        public Instruction iterator = null!;
        public Instruction[] instructions = null!;
        /// <summary>The body's local slots, built when a body with locals first runs.</summary>
        [Newtonsoft.Json.JsonIgnore]
        internal NeoScript.NeoScriptScopeLayout? bodyLayout;
        /// <summary>The executor's loop state from the last run that completed, reused by the next.</summary>
        [Newtonsoft.Json.JsonIgnore]
        internal object? idleState;
    }

    /// <summary>Mirror of the P50 <c>forEach</c> instruction.</summary>
    public sealed class ForEachInstruction : Instruction, ISchemaResolutionSite
    {
        public ForEachInstruction()
            : base(InstructionCode.ForEach)
        {
        }

        public LoopBinding binding = null!;
        public Pointer collectionPointer = null!;
        public TypeInfo collectionTypeInfo = null!;
        public Instruction[] instructions = null!;
        /// <summary>The body's local slots, built when a body with locals first runs.</summary>
        [Newtonsoft.Json.JsonIgnore]
        internal NeoScript.NeoScriptScopeLayout? bodyLayout;
        /// <summary>The executor's loop state from the last run that completed, reused by the next.</summary>
        [Newtonsoft.Json.JsonIgnore]
        internal object? idleState;
        /// <summary>
        /// The client whose run parked <see cref="idleState"/>. The state
        /// keeps that run's list entries, so the client forgets it as it
        /// does any site.
        /// </summary>
        [Newtonsoft.Json.JsonIgnore]
        internal object? idleStateClient;

        void ISchemaResolutionSite.ForgetResolution()
        {
            idleState = null;
            idleStateClient = null;
        }
    }

    /// <summary>Exits the nearest enclosing loop or switch.</summary>
    public sealed class BreakInstruction : Instruction
    {
        public BreakInstruction()
            : base(InstructionCode.Break)
        {
        }
    }

    /// <summary>Advances the nearest enclosing loop.</summary>
    public sealed class ContinueInstruction : Instruction
    {
        public ContinueInstruction()
            : base(InstructionCode.Continue)
        {
        }
    }

    /// <summary>
    /// One normalized case section in the P51 <c>switch</c> instruction.
    /// Adjacent source labels share one section and one instruction body.
    /// </summary>
    public class SwitchSection
    {
        public Value[] labels = null!;
        public Instruction[] instructions = null!;
    }

    /// <summary>Mirror of the P51 <c>switch</c> instruction.</summary>
    public sealed class SwitchInstruction : Instruction
    {
        public SwitchInstruction()
            : base(InstructionCode.Switch)
        {
        }

        public Pointer selector = null!;
        public TypeInfo selectorTypeInfo = null!;
        public SwitchSection[] sections = null!;
        public Instruction[]? defaultInstructions;
        /// <summary>The section index of each normalized case label, cached by the runtime on first validation.</summary>
        [Newtonsoft.Json.JsonIgnore]
        internal NeoScriptExecutor.SwitchLabelIndex? sectionByLabel;
    }

    /// <summary>Read-only caught-message binding for a P52 catch clause.</summary>
    public class CatchBinding
    {
        public string id = null!;
        public TypeInfo typeInfo = null!;
        [JsonProperty("readonly")]
        public bool isReadonly;
    }

    public sealed class RethrowInstruction : Instruction
    {
        public RethrowInstruction() : base(InstructionCode.Rethrow) { }
    }

    /// <summary>One ordered catch clause in a P52 try instruction.</summary>
    public class CatchClause
    {
        public CatchBinding binding = null!;
        public BooleanExpression? filter;
        public Instruction[] instructions = null!;
    }

    /// <summary>Mirror of the P52 <c>try</c> instruction.</summary>
    public sealed class TryInstruction : Instruction
    {
        public TryInstruction()
            : base(InstructionCode.Try)
        {
        }

        public Instruction[] instructions = null!;
        public CatchClause[] catches = null!;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Instruction[]? finallyInstructions;
    }

    /// <summary>
    /// Shared shape of the two NSAction subscription instructions
    /// (P62 §3.2). <see cref="target"/> is the same
    /// <see cref="WriteTarget"/> an ordinary member assign carries — a
    /// subscription <em>is</em> a member-value write, so it rides the same
    /// writability plumbing — and <see cref="listener"/> is the pointer a
    /// method group lowers to at a delegate position: one evaluating to a
    /// member target (<c>{ memberId, valueId }</c>), never to a closure.
    /// </summary>
    public abstract class ActionListenerInstruction : Instruction
    {
        private protected ActionListenerInstruction()
            : base(InstructionCode.ActionListener)
        {
        }

        public WriteTarget target = null!;
        public Pointer listener = null!;
    }

    /// <summary>
    /// Mirror of <c>INSInstructionAddActionListener</c>. Adding an identity
    /// the set already holds is a no-op (P62 §3.2).
    /// </summary>
    public sealed class AddActionListenerInstruction : ActionListenerInstruction
    {
    }

    /// <summary>
    /// Mirror of <c>INSInstructionRemoveActionListener</c>. Removing an
    /// absent identity is a no-op (P62 §3.2).
    /// </summary>
    public sealed class RemoveActionListenerInstruction : ActionListenerInstruction
    {
    }

    public sealed class ChangeListenerTarget
    {
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? kind;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Pointer? owner;
        public string memberId = null!;
        public TypeInfo typeInfo = null!;
        public string writability = null!;
    }

    public abstract class ChangeListenerInstruction : Instruction
    {
        private protected ChangeListenerInstruction() : base(InstructionCode.ChangeListener)
        {
        }

        public ChangeListenerTarget target = null!;
    }

    /// <summary><c>member.OnChanged += listener</c> or <c>-= listener</c>.</summary>
    public abstract class ChangeListenerEditInstruction : ChangeListenerInstruction
    {
        public Pointer listener = null!;
    }

    public sealed class AddChangeListenerInstruction : ChangeListenerEditInstruction
    {
    }

    public sealed class RemoveChangeListenerInstruction : ChangeListenerEditInstruction
    {
    }

    /// <summary><c>member.OnChanged.Clear()</c> empties the listener set.</summary>
    public sealed class ClearChangeListenersInstruction : ChangeListenerInstruction
    {
    }

    public class InstructionConverter : DiscriminatedConverter<Instruction>
    {
        protected override Type? ResolveSubclass(JToken discriminator)
        {
            switch (discriminator.Value<string>())
            {
                case InstructionKind.Debug:
                    return typeof(DebugInstruction);
                case InstructionKind.Variable:
                    return typeof(VariableInstruction);
                case InstructionKind.If:
                    return typeof(IfInstruction);
                case InstructionKind.YieldReturn:
                    return typeof(YieldReturnInstruction);
                case InstructionKind.YieldBreak:
                    return typeof(YieldBreakInstruction);
                case InstructionKind.Return:
                    return typeof(ReturnInstruction);
                case InstructionKind.Throw:
                    return typeof(ThrowInstruction);
                case InstructionKind.Rethrow:
                    return typeof(RethrowInstruction);
                case InstructionKind.Assign:
                    return typeof(AssignInstruction);
                case InstructionKind.CollectionCall:
                    return typeof(CollectionCallInstruction);
                case InstructionKind.FunctionCall:
                    return typeof(FunctionCallInstruction);
                case InstructionKind.While:
                    return typeof(WhileInstruction);
                case InstructionKind.DoWhile:
                    return typeof(DoWhileInstruction);
                case InstructionKind.For:
                    return typeof(ForInstruction);
                case InstructionKind.ForEach:
                    return typeof(ForEachInstruction);
                case InstructionKind.Break:
                    return typeof(BreakInstruction);
                case InstructionKind.Continue:
                    return typeof(ContinueInstruction);
                case InstructionKind.Switch:
                    return typeof(SwitchInstruction);
                case InstructionKind.Try:
                    return typeof(TryInstruction);
                case InstructionKind.AddActionListener:
                    return typeof(AddActionListenerInstruction);
                case InstructionKind.RemoveActionListener:
                    return typeof(RemoveActionListenerInstruction);
                case InstructionKind.AddChangeListener:
                    return typeof(AddChangeListenerInstruction);
                case InstructionKind.RemoveChangeListener:
                    return typeof(RemoveChangeListenerInstruction);
                case InstructionKind.ClearChangeListeners:
                    return typeof(ClearChangeListenersInstruction);
                default:
                    return null;
            }
        }

        protected override void ValidateObject(JObject obj, Type concrete)
        {
            if (concrete == typeof(AssignInstruction) && obj.TryGetValue("bindings", out JToken? bindings))
            {
                if (bindings is not JArray array)
                    throw new JsonSerializationException("Assignment bindings must be an array.");
                foreach (JToken binding in array)
                {
                    if (binding is not JObject variable || variable["id"]?.Type != JTokenType.String
                        || variable["typeInfo"] is not JObject || !IsPointerObject(variable["pointer"]))
                        throw new JsonSerializationException("Assignment binding requires id, typeInfo, and pointer.");
                }
            }
            if (concrete == typeof(DebugInstruction))
            {
                string? severity = obj["severity"]?.Value<string>();
                if (severity is not ("log" or "warning" or "error" or "assert"))
                    throw new JsonSerializationException("Debug instruction severity must be log, warning, error, or assert.");
                if (!IsPointerObject(obj["message"]))
                    throw new JsonSerializationException("Debug instruction requires a message pointer.");
                if (obj["messageType"] is not JObject)
                    throw new JsonSerializationException("Debug instruction requires message type information.");
                if (severity == "assert" && !IsPointerObject(obj["condition"]))
                    throw new JsonSerializationException("Debug.Assert instruction requires a condition pointer.");
                if (severity != "assert" && obj["condition"] is not null)
                    throw new JsonSerializationException("Only Debug.Assert instructions accept a condition pointer.");
            }
            if (typeof(ChangeListenerInstruction).IsAssignableFrom(concrete))
            {
                if (obj["target"] is not JObject target)
                    throw new JsonSerializationException("Change listener instruction requires a target.");
                if (target.Value<string>("kind") == "static")
                {
                    if (target["owner"] is not null)
                        throw new JsonSerializationException("Static change listener target cannot have an owner pointer.");
                }
                else
                {
                    if (target["kind"] is not null)
                        throw new JsonSerializationException("Change listener target kind must be static or absent.");
                    if (target["owner"] is not JObject)
                        throw new JsonSerializationException("Change listener target requires an owner pointer.");
                }
                if (string.IsNullOrWhiteSpace(target["memberId"]?.Value<string>()))
                    throw new JsonSerializationException("Change listener target requires a member id.");
                if (target["typeInfo"] is not JObject)
                    throw new JsonSerializationException("Change listener target requires type information.");
            }
            if (typeof(ChangeListenerEditInstruction).IsAssignableFrom(concrete) && obj["listener"] is not JObject)
                throw new JsonSerializationException("Change listener instruction requires a listener pointer.");
            if (concrete == typeof(FunctionCallInstruction)
                && obj["call"]?.Type != JTokenType.Object)
            {
                throw new JsonSerializationException(
                    "FunctionCallInstruction must contain a 'call' object.");
            }
            if (typeof(WhileInstruction).IsAssignableFrom(concrete)
                && (obj["condition"] is not JObject loopCondition
                    || !IsValidBooleanExpression(loopCondition)
                    || obj["instructions"]?.Type != JTokenType.Array))
            {
                throw new JsonSerializationException(
                    "Conditional loop must contain a valid condition and instructions array.");
            }
            if (concrete == typeof(ForInstruction)
                && !IsValidForInstruction(obj))
            {
                throw new JsonSerializationException(
                    "ForInstruction must contain a valid initializer, condition, assignment iterator, and instructions array.");
            }
            if (concrete == typeof(ForEachInstruction)
                && !IsValidForEachInstruction(obj))
            {
                throw new JsonSerializationException(
                    "ForEachInstruction must contain a read-only binding, collection pointer, required collection type, and instructions array.");
            }
            if (concrete == typeof(SwitchInstruction)
                && !IsValidSwitchInstruction(obj))
            {
                throw new JsonSerializationException(
                    "SwitchInstruction must contain a scalar or enum selector type, normalized unique labels, instruction sections, and an optional default instruction array.");
            }
            if (concrete == typeof(TryInstruction)
                && !IsValidTryInstruction(obj))
            {
                throw new JsonSerializationException(
                    "TryInstruction must contain an instruction array and ordered catch clauses with unique read-only string or NeoError bindings, valid optional filters, and at most one final unfiltered catch.");
            }
            if (typeof(ActionListenerInstruction).IsAssignableFrom(concrete)
                && !IsValidActionListenerInstruction(obj))
            {
                throw new JsonSerializationException(
                    "Action listener instruction must contain a write target with a pointer, a type info, an optional writability, and a 'listener' pointer.");
            }
        }

        private static bool IsValidActionListenerInstruction(JObject obj)
        {
            return obj["target"] is JObject target
                && IsPointerObject(target["pointer"])
                && target["typeInfo"]?.Type == JTokenType.Object
                && IsOptionalWritability(target["writability"])
                && IsPointerObject(obj["listener"]);
        }

        private static bool IsValidForInstruction(JObject obj)
        {
            if (obj["initializer"] is not JObject initializer
                || !IsNonEmptyString(initializer["id"])
                || initializer["typeInfo"]?.Type != JTokenType.Object
                || !IsPointerObject(initializer["pointer"]))
            {
                return false;
            }
            if (obj["condition"] is not JObject condition
                || !IsValidBooleanExpression(condition))
            {
                return false;
            }
            if (obj["iterator"] is not JObject iterator)
                return false;
            if (iterator["type"]?.Value<string>() == InstructionKind.FunctionCall)
            {
                if (iterator["call"] is not JObject call || call["type"]?.Value<string>() != PointerKind.CallFunction)
                    return false;
                try
                {
                    call.ToObject<CallFunctionPointer>(NeoInterningJsonReader.ProjectSerializer);
                }
                catch (JsonException) { return false; }
            }
            else if (iterator["type"]?.Value<string>() != InstructionKind.Assign
                || iterator["target"] is not JObject target
                || !IsPointerObject(target["pointer"])
                || target["typeInfo"]?.Type != JTokenType.Object
                || !IsOptionalWritability(target["writability"])
                || !IsAssignmentOperator(iterator["operator"])
                || !IsPointerObject(iterator["pointer"]))
            {
                return false;
            }
            return obj["instructions"]?.Type == JTokenType.Array;
        }

        private static bool IsValidBooleanExpression(JObject expression)
        {
            if (expression["condition"] is not JObject condition
                || !IsComparisonOperator(condition["type"])
                || !IsPointerObject(condition["operand1"])
                || !IsPointerObject(condition["operand2"]))
            {
                return false;
            }
            if (expression["connective"] is null
                || expression["connective"]!.Type == JTokenType.Null)
            {
                return true;
            }
            return expression["connective"] is JObject connective
                && (connective["type"]?.Value<string>() == LogicalOpKind.And
                    || connective["type"]?.Value<string>() == LogicalOpKind.Or)
                && connective["to"] is JObject next
                && IsValidBooleanExpression(next);
        }

        private static bool IsComparisonOperator(JToken? token)
        {
            if (token?.Type != JTokenType.String)
                return false;

            switch (token.Value<string>())
            {
                case OperatorKind.GreaterThan:
                case OperatorKind.GreaterThanOrEqualTo:
                case OperatorKind.LessThan:
                case OperatorKind.LessThanOrEqualTo:
                case OperatorKind.EqualTo:
                case OperatorKind.DoesNotEqual:
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsValidForEachInstruction(JObject obj)
        {
            if (obj["binding"] is not JObject binding
                || !IsNonEmptyString(binding["id"])
                || binding["typeInfo"]?.Type != JTokenType.Object
                || binding["readonly"]?.Type != JTokenType.Boolean
                || binding["readonly"]!.Value<bool>() != true
                || !IsOptionalWritability(binding["writability"]))
            {
                return false;
            }
            if (!IsPointerObject(obj["collectionPointer"])
                || obj["collectionTypeInfo"] is not JObject collectionType
                || collectionType["required"]?.Type != JTokenType.Boolean
                || collectionType["required"]!.Value<bool>() != true
                || collectionType["type"]?.Type != JTokenType.Integer)
            {
                return false;
            }

            MemberKind kind = (MemberKind)collectionType["type"]!.Value<int>();
            if (kind == MemberKind.Interface)
                return IsNonEmptyString(collectionType["interfaceId"]) && obj["instructions"]?.Type == JTokenType.Array;
            if (kind == MemberKind.Class)
                return IsNonEmptyString(collectionType["classId"]) && obj["instructions"]?.Type == JTokenType.Array;
            if (collectionType["entryTypeInfo"]?.Type != JTokenType.Object
                || (kind != MemberKind.List && kind != MemberKind.Set
                    && kind != MemberKind.Dictionary && kind != MemberKind.Lookup))
            {
                return false;
            }
            if (kind == MemberKind.Lookup
                && collectionType["collectionMemberId"] is not null
                && !IsNonEmptyString(collectionType["collectionMemberId"]))
            {
                return false;
            }
            if (kind == MemberKind.Lookup
                && collectionType["collectionValueId"] is JToken collectionValueId
                && collectionValueId.Type != JTokenType.Null
                && (!IsNonEmptyString(collectionValueId)
                    || !IsNonEmptyString(collectionType["collectionMemberId"])))
            {
                return false;
            }
            return obj["instructions"]?.Type == JTokenType.Array;
        }

        private static bool IsValidSwitchInstruction(JObject obj)
        {
            if (!IsPointerObject(obj["selector"])
                || obj["selectorTypeInfo"] is not JObject selectorType
                || !TryGetSwitchType(
                    selectorType,
                    out MemberKind selectorKind,
                    out bool selectorRequired,
                    out string? selectorEnumId)
                || obj["sections"] is not JArray sections)
            {
                return false;
            }
            if (obj.TryGetValue("defaultInstructions", out JToken? defaultBody)
                && defaultBody.Type != JTokenType.Null
                && defaultBody.Type != JTokenType.Array)
            {
                return false;
            }

            var normalizedLabels = new System.Collections.Generic.HashSet<string>(
                StringComparer.Ordinal);
            foreach (JToken sectionToken in sections)
            {
                if (sectionToken is not JObject section
                    || section["labels"] is not JArray labels
                    || labels.Count == 0
                    || section["instructions"]?.Type != JTokenType.Array)
                {
                    return false;
                }
                foreach (JToken labelToken in labels)
                {
                    if (labelToken is not JObject label
                        || !TryNormalizeSwitchLabel(
                            label,
                            selectorKind,
                            selectorRequired,
                            selectorEnumId,
                            out string? key)
                        || !normalizedLabels.Add(key!))
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        private static bool IsValidTryInstruction(JObject obj)
        {
            if (obj["instructions"]?.Type != JTokenType.Array
                || obj["catches"] is not JArray catches
                || (catches.Count == 0 && obj["finallyInstructions"] is not JArray)
                || (obj["finallyInstructions"] is { } cleanup && cleanup is not JArray))
            {
                return false;
            }

            var bindingIds = new System.Collections.Generic.HashSet<string>(
                StringComparer.Ordinal);
            bool foundFallback = false;
            for (int i = 0; i < catches.Count; i++)
            {
                if (catches[i] is not JObject clause
                    || clause["binding"] is not JObject binding
                    || !IsNonEmptyString(binding["id"])
                    || !bindingIds.Add(binding["id"]!.Value<string>()!)
                    || binding["readonly"]?.Type != JTokenType.Boolean
                    || binding["readonly"]!.Value<bool>() != true
                    || binding["typeInfo"] is not JObject bindingType
                    || bindingType["type"]?.Type != JTokenType.Integer
                    || (MemberKind)bindingType["type"]!.Value<int>()
                        is not (MemberKind.String or MemberKind.Class or MemberKind.Generic)
                    || bindingType["required"]?.Type != JTokenType.Boolean
                    || bindingType["required"]!.Value<bool>() != true
                    || clause["instructions"]?.Type != JTokenType.Array)
                {
                    return false;
                }

                bool unfiltered = !clause.TryGetValue(
                        "filter",
                        out JToken? filter)
                    || filter.Type == JTokenType.Null;
                if (unfiltered && (MemberKind)bindingType["type"]!.Value<int>() == MemberKind.String)
                {
                    if (foundFallback || i != catches.Count - 1)
                    {
                        return false;
                    }
                    foundFallback = true;
                }
                else if (!unfiltered && (filter is not JObject expression
                    || !IsValidBooleanExpression(expression)))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool TryGetSwitchType(
            JObject typeInfo,
            out MemberKind kind,
            out bool required,
            out string? enumId)
        {
            kind = default;
            required = false;
            enumId = null;
            if (typeInfo["type"]?.Type != JTokenType.Integer
                || typeInfo["required"]?.Type != JTokenType.Boolean)
            {
                return false;
            }
            kind = (MemberKind)typeInfo["type"]!.Value<int>();
            required = typeInfo["required"]!.Value<bool>();
            if (kind != MemberKind.Int
                && kind != MemberKind.String
                && kind != MemberKind.Bool
                && kind != MemberKind.Enum)
            {
                return false;
            }
            if (kind == MemberKind.Enum)
            {
                enumId = typeInfo["enumId"]?.Value<string>();
                return !string.IsNullOrEmpty(enumId);
            }
            return true;
        }

        internal static bool TryNormalizeSwitchLabel(
            JObject label,
            MemberKind selectorKind,
            bool selectorRequired,
            string? selectorEnumId,
            out string? key)
        {
            key = null;
            if (label["typeInfo"] is not JObject labelType
                || !label.TryGetValue("value", out JToken? value))
            {
                return false;
            }
            if (value.Type == JTokenType.Null)
            {
                if (selectorRequired
                    || labelType["type"]?.Type != JTokenType.Integer
                    || (MemberKind)labelType["type"]!.Value<int>()
                        != MemberKind.Null
                    || labelType["required"]?.Type != JTokenType.Boolean
                    || labelType["required"]!.Value<bool>() != true)
                {
                    return false;
                }
                key = "null";
                return true;
            }
            if (!TryGetSwitchType(
                    labelType,
                    out MemberKind labelKind,
                    out bool labelRequired,
                    out string? labelEnumId)
                || labelKind != selectorKind
                || !labelRequired
                || (selectorKind == MemberKind.Enum
                    && !string.Equals(
                        selectorEnumId,
                        labelEnumId,
                        StringComparison.Ordinal)))
            {
                return false;
            }
            switch (selectorKind)
            {
                case MemberKind.Int:
                    if (value.Type != JTokenType.Integer
                        && value.Type != JTokenType.Float)
                    {
                        return false;
                    }
                    double integer = value.Value<double>();
                    if (double.IsNaN(integer)
                        || double.IsInfinity(integer)
                        || !NeoNumbers.IsWhole(integer)
                        || System.Math.Abs(integer) > 9007199254740991d)
                    {
                        return false;
                    }
                    if (integer == 0d)
                        integer = 0d;
                    key = "int:" + integer.ToString(
                        "R",
                        System.Globalization.CultureInfo.InvariantCulture);
                    return true;
                case MemberKind.String:
                    if (value.Type != JTokenType.String)
                        return false;
                    key = "string:" + value.Value<string>();
                    return true;
                case MemberKind.Bool:
                    if (value.Type != JTokenType.Boolean)
                        return false;
                    key = value.Value<bool>() ? "bool:true" : "bool:false";
                    return true;
                case MemberKind.Enum:
                    if (value is not JArray enumOptions
                        || enumOptions.Count != 1
                        || enumOptions[0]?.Type != JTokenType.String
                        || string.IsNullOrEmpty(enumOptions[0]!.Value<string>()))
                    {
                        return false;
                    }
                    key = "enum:" + selectorEnumId + ":" +
                        enumOptions[0]!.Value<string>();
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsPointerObject(JToken? token) =>
            token is JObject pointer && IsNonEmptyString(pointer["type"]);

        private static bool IsNonEmptyString(JToken? token) =>
            token?.Type == JTokenType.String
            && !string.IsNullOrEmpty(token.Value<string>());

        private static bool IsAssignmentOperator(JToken? token)
        {
            if (token?.Type != JTokenType.String)
                return false;
            return token.Value<string>() switch
            {
                "=" or "+=" or "-=" or "*=" or "/=" or "%=" or "++" or "--" => true,
                _ => false,
            };
        }

        private static bool IsOptionalWritability(JToken? token)
        {
            if (token is null || token.Type == JTokenType.Null)
                return true;
            if (token.Type != JTokenType.String)
                return false;
            return token.Value<string>() switch
            {
                WritabilityKind.Local
                    or WritabilityKind.Save
                    or WritabilityKind.Session
                    or WritabilityKind.Immutable
                    or WritabilityKind.ImmutableToSaveLookup
                    or WritabilityKind.ImmutableToSessionLookup
                    or WritabilityKind.Runtime
                    or WritabilityKind.ReadOnly
                    or WritabilityKind.Setter => true,
                _ => false,
            };
        }
    }
}
