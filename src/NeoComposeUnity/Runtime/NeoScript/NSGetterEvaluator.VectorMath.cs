// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript.Numerics;

namespace NeoCompose.Runtime.NeoScript
{
    public static partial class NSGetterEvaluator
    {
        private static object? EvalVectorOp(FunctionVectorOpInfo info, NeoScriptScope scope, Context ctx)
        {
            VectorShape shape = EvalVectorOpComponents(info, scope, ctx, out VectorComponents result);
            return shape switch
            {
                VectorShape.Null => null,
                VectorShape.Scalar => Box(result.x),
                _ => BoxVector(result, shape),
            };
        }

        /// <summary>
        /// Evaluates a vector constructor or vector-valued operation as
        /// <see cref="EvalPointer"/> would, writing a vector or color result
        /// into <paramref name="buffer"/> when that is exactly the payload type
        /// <see cref="BoxVector"/> would build, else into a new payload that
        /// becomes the buffer. <paramref name="buffered"/> is false for a
        /// null or number result, which <paramref name="value"/> then holds.
        /// False, having evaluated nothing, for any other pointer.
        /// </summary>
        internal static bool TryEvalVectorInto(
            Pointer pointer, NeoScriptScope scope, Context ctx, ref object? buffer, out bool buffered, out object? value)
        {
            if (!TryEvalVectorComponents(pointer, scope, ctx, out VectorComponents result, out VectorShape shape))
            {
                buffered = false;
                value = null;
                return false;
            }
            buffered = true;
            switch (shape)
            {
                case VectorShape.Null:
                    buffered = false;
                    value = null;
                    return true;
                case VectorShape.Scalar:
                    buffered = false;
                    value = Box(result.x);
                    return true;
                case VectorShape.Vector2:
                    if (buffer is not null && buffer.GetType() == typeof(NeoVector2Value))
                    {
                        var vector = (NeoVector2Value)buffer;
                        vector.x = result.x;
                        vector.y = result.y;
                        value = vector;
                        return true;
                    }
                    break;
                case VectorShape.Vector3:
                    if (buffer is not null && buffer.GetType() == typeof(NeoVector3Value))
                    {
                        var vector = (NeoVector3Value)buffer;
                        vector.x = result.x;
                        vector.y = result.y;
                        vector.z = result.z;
                        value = vector;
                        return true;
                    }
                    break;
                case VectorShape.Color:
                    if (buffer is not null && buffer.GetType() == typeof(NeoColorValue))
                    {
                        var color = (NeoColorValue)buffer;
                        color.r = (float)result.x;
                        color.g = (float)result.y;
                        color.b = (float)result.z;
                        color.a = (float)result.w;
                        value = color;
                        return true;
                    }
                    break;
            }
            value = buffer = BoxVector(result, shape);
            return true;
        }

        private static object BoxVector(VectorComponents value, VectorShape shape) => shape switch
        {
            VectorShape.Color => new NeoColorValue { r = (float)value.x, g = (float)value.y, b = (float)value.z, a = (float)value.w },
            VectorShape.Vector3 => new NeoVector3Value { x = value.x, y = value.y, z = value.z },
            _ => new NeoVector2Value { x = value.x, y = value.y },
        };

        /// <summary>
        /// A vector operation's result as components, so a nested vector
        /// expression reaches its consumer without a heap value.
        /// </summary>
        private static VectorShape EvalVectorOpComponents(
            FunctionVectorOpInfo info, NeoScriptScope scope, Context ctx, out VectorComponents result)
        {
            result = default;
            VectorOpPlan plan = info.plan ?? PlanVectorOp(info);
            VectorOperation op = plan.operation;
            bool integer = plan.integer;
            int count = plan.count;
            Pointer[] arguments = info.argPointers;
            VectorComponents left = default;
            VectorComponents right = default;
            int vectorIndex = 0;
            double scalar = 0;
            for (int index = 0; index < arguments.Length; index++)
            {
                object? value;
                // A number literal scalar reads as its resolved number, as
                // EvalPointer would hand back that double.
                if (index == plan.scalarIndex && arguments[index] is ValuePointer { primitiveResolved: true, primitive: double literal })
                {
                    scalar = VectorScalar(info, literal, integer);
                    continue;
                }
                if (index != plan.scalarIndex
                    && TryReadLocalVectorOperand(arguments[index], scope, ctx, count, out VectorComponents local))
                {
                    for (int i = 0; i < count; i++)
                        local.Set(i, CheckedVectorComponent(local.Get(i), i, info.kind, info.op, index, integer));
                    if (vectorIndex++ == 0)
                        left = local;
                    else
                        right = local;
                    continue;
                }
                if (index != plan.scalarIndex
                    && TryEvalVectorComponents(arguments[index], scope, ctx, out VectorComponents nested, out VectorShape nestedShape))
                {
                    bool fits = count == 4
                        ? nestedShape == VectorShape.Color
                        : nestedShape == VectorShape.Vector3 || count == 2 && nestedShape == VectorShape.Vector2;
                    if (fits)
                    {
                        for (int i = 0; i < count; i++)
                            nested.Set(i, CheckedVectorComponent(nested.Get(i), i, info.kind, info.op, index, integer));
                        if (vectorIndex++ == 0)
                            left = nested;
                        else
                            right = nested;
                        continue;
                    }
                    value = nestedShape == VectorShape.Null ? null : BoxVector(nested, nestedShape);
                }
                else
                {
                    value = EvalPointer(arguments[index], scope, ctx);
                }
                // A number or a vector payload is its own value.
                if (value is not double && (value is null || !IsVectorPayload(value)))
                    value = UnwrapGeneratedValue(ResolveValueIfId(value, ctx), ctx);
                if (value is null)
                {
                    if (info.optional == true)
                        return VectorShape.Null;
                    throw new NSGetterRuntimeError($"{info.kind}.{info.op} argument {index + 1} is null.", NeoErrorContract.NeoArgumentError);
                }
                if (index == plan.scalarIndex)
                {
                    if (!TryAsDouble(value, out double number))
                        throw new NSGetterRuntimeError($"{info.kind}.{info.op} argument {index + 1} must be a number.", NeoErrorContract.NeoArgumentError);
                    scalar = VectorScalar(info, number, integer);
                }
                else
                {
                    VectorComponents captured = ReadVectorOperand(value, info.kind, info.op, index, integer, count);
                    if (vectorIndex++ == 0)
                        left = captured;
                    else
                        right = captured;
                }
            }
            // An int vector's divide throws NeoDivideByZeroError from NeoInt32.Divide.
            if (op == VectorOperation.Divide && scalar == 0 && !integer)
                throw new NeoRuntimeError(NeoErrorClass.NeoDivideByZeroError, "Division by zero");
            if (op == VectorOperation.Lerp)
                scalar = scalar < 0 ? 0 : scalar > 1 ? 1 : scalar;
            VectorComponents difference = default;
            double sum = 0;
            bool between = op is VectorOperation.Distance or VectorOperation.MoveTowards;
            if (between)
            {
                for (int i = 0; i < count; i++)
                    difference.Set(i, VectorRound(right.Get(i) - left.Get(i), integer));
            }
            if (integer && op == VectorOperation.SqrMagnitude)
            {
                result.x = IntSqrMagnitude(left, count);
                return VectorShape.Scalar;
            }
            if (between || op is VectorOperation.Magnitude or VectorOperation.SqrMagnitude or VectorOperation.Normalized or VectorOperation.Dot)
            {
                for (int i = 0; i < count; i++)
                {
                    double x = between ? difference.Get(i) : left.Get(i);
                    double y = op == VectorOperation.Dot ? right.Get(i) : x;
                    double product = VectorRound(x * y, integer);
                    sum = i == 0 ? product : VectorRound(sum + product, integer);
                }
                if (op is VectorOperation.SqrMagnitude or VectorOperation.Dot)
                {
                    result.x = sum;
                    return VectorShape.Scalar;
                }
                if (op is VectorOperation.Magnitude or VectorOperation.Distance)
                {
                    result.x = (float)Math.Sqrt(sum);
                    return VectorShape.Scalar;
                }
            }
            double magnitude = (float)Math.Sqrt(sum);
            bool reached = op == VectorOperation.MoveTowards && (sum == 0 || (scalar >= 0 && VectorRound(scalar * scalar, false) >= sum));
            bool wraps = integer && op is VectorOperation.Add or VectorOperation.Subtract or VectorOperation.Negate
                or VectorOperation.Multiply or VectorOperation.ScaleLeft or VectorOperation.Divide;
            for (int i = 0; i < count; i++)
            {
                double x = left.Get(i);
                double y = right.Get(i);
                double component = wraps
                    ? IntComponent(op, x, y, scalar)
                    : op switch
                    {
                        VectorOperation.Add => VectorRound(x + y, false),
                        VectorOperation.Subtract => VectorRound(x - y, false),
                        VectorOperation.Negate => VectorRound(-x, false),
                        VectorOperation.Multiply or VectorOperation.ScaleLeft => VectorRound(x * scalar, false),
                        VectorOperation.Divide => VectorRound(x / scalar, false),
                        VectorOperation.Normalized => magnitude > (float)0.00001 ? VectorRound(x / magnitude, false) : 0,
                        VectorOperation.Lerp => VectorRound(x + VectorRound(VectorRound(y - x, false) * scalar, false), false),
                        VectorOperation.MoveTowards => reached ? y : VectorRound(x + VectorRound(VectorRound(difference.Get(i) / magnitude, false) * scalar, false), false),
                        VectorOperation.Min => EvalFloatMathOp(MathOp.Min, "min", x, y, 0),
                        VectorOperation.Max => EvalFloatMathOp(MathOp.Max, "max", x, y, 0),
                        VectorOperation.Cross => CrossComponent(left, right, i),
                        _ => throw new NSGetterRuntimeError($"Unknown vector operation '{info.op}'.", NeoErrorContract.NeoArgumentError),
                    };
                result.Set(i, component);
            }
            return plan.color ? VectorShape.Color : count == 3 ? VectorShape.Vector3 : VectorShape.Vector2;
        }

        /// <summary>
        /// Evaluates a nested vector constructor or vector-valued operation
        /// to components. False, having evaluated nothing, for any other
        /// pointer. An unplanned operation plans on its ordinary first read.
        /// </summary>
        private static bool TryEvalVectorComponents(
            Pointer pointer, NeoScriptScope scope, Context ctx, out VectorComponents components, out VectorShape shape)
        {
            if (pointer is FunctionPointer function)
            {
                if (function.function is VectorConstructorFunction constructor)
                {
                    if (pointer.source is null)
                    {
                        shape = EvalVectorConstructorComponents(constructor.info, scope, ctx, out components);
                        return true;
                    }
                    try
                    {
                        shape = EvalVectorConstructorComponents(constructor.info, scope, ctx, out components);
                        return true;
                    }
                    catch (Exception error) when (ctx.trace.Attach(error, pointer.source))
                    {
                        throw;
                    }
                }
                if (function.function is VectorOpFunction { info: { plan: { yieldsVector: true } } operation })
                {
                    if (pointer.source is null)
                    {
                        shape = EvalVectorOpComponents(operation, scope, ctx, out components);
                        return true;
                    }
                    long previous = ctx.trace.CurrentPosition;
                    ctx.trace.Position(pointer.source);
                    try
                    {
                        shape = EvalVectorOpComponents(operation, scope, ctx, out components);
                        return true;
                    }
                    catch (Exception error) when (ctx.trace.Attach(error))
                    {
                        throw;
                    }
                    finally
                    {
                        ctx.trace.Position(previous);
                    }
                }
            }
            components = default;
            shape = VectorShape.Null;
            return false;
        }

        private static double VectorScalar(FunctionVectorOpInfo info, double number, bool integer)
        {
            if (integer && (!NeoNumbers.IsWhole(number) || double.IsInfinity(number)))
                throw new NSGetterRuntimeError($"{info.kind}.{info.op} scalar must be an integer.", NeoErrorContract.NeoArgumentError);
            return VectorRound(number, integer);
        }

        /// <summary>
        /// A vector constructor's components. One whose components are all
        /// number literals builds the same components every time, so its
        /// first successful build is kept on the info and reused.
        /// </summary>
        private static VectorShape EvalVectorConstructorComponents(
            FunctionVectorConstructorInfo info,
            NeoScriptScope scope,
            Context ctx,
            out VectorComponents components)
        {
            if (info.constant > 0)
            {
                components.x = info.constantX;
                components.y = info.constantY;
                components.z = info.constantZ;
                components.w = info.constantW;
                return (VectorShape)info.constantShape;
            }
            VectorShape shape = BuildVectorConstructorComponents(info, scope, ctx, out components);
            if (info.constant == 0)
            {
                // Literals resolve on their first evaluation, which the build just ran.
                bool literals = true;
                foreach (Pointer component in info.componentPointers)
                {
                    if (component is not ValuePointer { primitiveResolved: true, primitiveIsNumber: true })
                        literals = false;
                }
                if (literals)
                {
                    info.constantX = components.x;
                    info.constantY = components.y;
                    info.constantZ = components.z;
                    info.constantW = components.w;
                    info.constantShape = (byte)shape;
                }
                info.constant = literals ? (sbyte)1 : (sbyte)-1;
            }
            return shape;
        }

        /// <summary>
        /// The components of an operand that is a local this frame's value
        /// slot holds as a vector or color payload of
        /// <paramref name="count"/> components, as <see cref="EvalVariable"/>
        /// and <see cref="ReadVectorOperand"/> would read them: such a
        /// payload is settled unless a held release waits on the read. One an
        /// enclosing frame holds reads the same when no held write could
        /// commit on the read. False, having read nothing, for any other operand.
        /// </summary>
        private static bool TryReadLocalVectorOperand(
            Pointer pointer, NeoScriptScope scope, Context ctx, int count, out VectorComponents components)
        {
            components = default;
            if (pointer is not VariablePointer local)
                return false;
            object? value;
            if (!scope.TryReadOwnValue(local, out value)
                && (ctx.client.HasPendingScriptWrites || !scope.TryReadSlotValue(local, out value)))
            {
                return false;
            }
            if (value is null || ctx.client.HoldsScriptReleases)
                return false;
            Type type = value.GetType();
            if (count == 4)
            {
                if (type != typeof(NeoColorValue))
                    return false;
                var color = (NeoColorValue)value;
                components.x = color.r;
                components.y = color.g;
                components.z = color.b;
                components.w = color.a;
                return true;
            }
            if (type == typeof(NeoVector3Value))
            {
                var vector3 = (NeoVector3Value)value;
                components.x = vector3.x;
                components.y = vector3.y;
                if (count == 3)
                    components.z = vector3.z;
                return true;
            }
            if (count != 2 || type != typeof(NeoVector2Value))
                return false;
            var vector = (NeoVector2Value)value;
            components.x = vector.x;
            components.y = vector.y;
            return true;
        }

        /// <summary>
        /// The operation an info names, checked once. A malformed info
        /// keeps no plan, so each evaluation of it throws.
        /// </summary>
        private static VectorOpPlan PlanVectorOp(FunctionVectorOpInfo info)
        {
            string? error = info.ValidationError();
            if (error is not null)
                throw new NSGetterRuntimeError(error);
            VectorOperation operation = info.op switch
            {
                "negate" => VectorOperation.Negate,
                "magnitude" => VectorOperation.Magnitude,
                "sqrMagnitude" => VectorOperation.SqrMagnitude,
                "normalized" => VectorOperation.Normalized,
                "add" => VectorOperation.Add,
                "subtract" => VectorOperation.Subtract,
                "multiply" => VectorOperation.Multiply,
                "scaleLeft" => VectorOperation.ScaleLeft,
                "divide" => VectorOperation.Divide,
                "dot" => VectorOperation.Dot,
                "cross" => VectorOperation.Cross,
                "distance" => VectorOperation.Distance,
                "min" => VectorOperation.Min,
                "max" => VectorOperation.Max,
                "lerp" => VectorOperation.Lerp,
                _ => VectorOperation.MoveTowards,
            };
            int scalarIndex = operation switch
            {
                VectorOperation.ScaleLeft => 0,
                VectorOperation.Multiply or VectorOperation.Divide => 1,
                VectorOperation.Lerp or VectorOperation.MoveTowards => 2,
                _ => -1,
            };
            var plan = new VectorOpPlan(
                operation,
                integer: info.kind is "Vector2Int" or "Vector3Int",
                color: info.kind == "Color",
                count: info.kind == "Color" ? 4 : info.kind is "Vector3" or "Vector3Int" ? 3 : 2,
                scalarIndex);
            info.plan = plan;
            return plan;
        }

        /// <summary>
        /// Whether <paramref name="value"/> is exactly a vector or color
        /// payload. Each is one type compare, where a base class test is a call.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static bool IsVectorPayload(object value)
        {
            Type type = value.GetType();
            return type == typeof(NeoVector2Value) || type == typeof(NeoVector3Value) || type == typeof(NeoColorValue);
        }

        /// <summary>
        /// An int vector's component arithmetic (P127 §3.1): exact and wrapped
        /// to 32 bits, as Unity's <c>Vector2Int</c> and <c>Vector3Int</c>
        /// operators compute on their int fields.
        /// </summary>
        private static double IntComponent(VectorOperation op, double x, double y, double scalar)
        {
            int a = NeoInt32.Wrap(x);
            return op switch
            {
                VectorOperation.Add => NeoInt32.Add(a, NeoInt32.Wrap(y), false),
                VectorOperation.Subtract => NeoInt32.Subtract(a, NeoInt32.Wrap(y), false),
                VectorOperation.Negate => NeoInt32.Negate(a, false),
                VectorOperation.Divide => NeoInt32.Divide(a, NeoInt32.Wrap(scalar)),
                _ => NeoInt32.Multiply(a, NeoInt32.Wrap(scalar), false),
            };
        }

        /// <summary><c>Vector2Int.sqrMagnitude</c>: unchecked int math, as Unity's.</summary>
        private static int IntSqrMagnitude(VectorComponents vector, int count)
        {
            int sum = 0;
            for (int i = 0; i < count; i++)
            {
                int component = NeoInt32.Wrap(vector.Get(i));
                sum = NeoInt32.Add(sum, NeoInt32.Multiply(component, component, false), false);
            }
            return sum;
        }

        private static double CrossComponent(VectorComponents a, VectorComponents b, int index)
        {
            int j = (index + 1) % 3;
            int k = (index + 2) % 3;
            return VectorRound(VectorRound(a.Get(j) * b.Get(k), false) - VectorRound(a.Get(k) * b.Get(j), false), false);
        }

        /// <summary>A float component rounds to 32 bits; an int component has no -0 (P127 §12.1).</summary>
        private static double VectorRound(double value, bool integer) => integer ? value + 0d : (float)value;

        private static VectorComponents ReadVectorOperand(object? value, string kind, string op, int argumentIndex, bool integer, int count)
        {
            if (value is null)
                throw new NSGetterRuntimeError($"vectorOp {kind} argument is null.", NeoErrorContract.NeoArgumentError);
            VectorComponents components = default;
            Type type = value.GetType();
            // The evaluator's own payloads, whose fields need no key lookup.
            bool payload = count == 4
                ? type == typeof(NeoColorValue)
                : type == typeof(NeoVector3Value) || count == 2 && type == typeof(NeoVector2Value);
            if (payload)
            {
                if (count == 4)
                {
                    var color = (NeoColorValue)value;
                    components.x = color.r;
                    components.y = color.g;
                    components.z = color.b;
                    components.w = color.a;
                }
                else
                {
                    var vector = (NeoVector2Value)value;
                    components.x = vector.x;
                    components.y = vector.y;
                    if (count == 3)
                        components.z = ((NeoVector3Value)value).z;
                }
            }
            for (int i = 0; i < count; i++)
            {
                double component;
                if (payload)
                    component = components.Get(i);
                else if (kind == "Color")
                {
                    if (!TryReadColorComponent(value, i == 0 ? "r" : i == 1 ? "g" : i == 2 ? "b" : "a", out float channel))
                        throw new NSGetterRuntimeError("vectorOp requires a Color argument.", NeoErrorContract.NeoArgumentError);
                    component = channel;
                }
                else if (!TryReadVectorComponent(value, i == 0 ? "x" : i == 1 ? "y" : "z", out component))
                {
                    throw new NSGetterRuntimeError($"vectorOp requires a {kind} argument.", NeoErrorContract.NeoArgumentError);
                }
                components.Set(i, CheckedVectorComponent(component, i, kind, op, argumentIndex, integer));
            }
            return components;
        }

        private static double CheckedVectorComponent(double component, int i, string kind, string op, int argumentIndex, bool integer)
        {
            if (integer && (!NeoNumbers.IsWhole(component) || double.IsInfinity(component)))
                throw new NSGetterRuntimeError($"{kind}.{op} argument {argumentIndex + 1} component '{(i == 0 ? "x" : i == 1 ? "y" : "z")}' must be an integer.", NeoErrorContract.NeoArgumentError);
            return VectorRound(component, integer);
        }

        private static NeoVector2Value? RoundVectorIngress(NeoVector2Value? value, MemberKind? kind)
        {
            if (value is null || kind is not (MemberKind.Vector2 or MemberKind.Vector3))
                return value;
            double x = (float)value.x;
            double y = (float)value.y;
            if (value is NeoVector3Value v3)
            {
                double z = (float)v3.z;
                return x == value.x && y == value.y && z == v3.z ? value : new NeoVector3Value { x = x, y = y, z = z };
            }
            return x == value.x && y == value.y ? value : new NeoVector2Value { x = x, y = y };
        }

        internal enum VectorOperation : byte
        {
            Negate,
            Magnitude,
            SqrMagnitude,
            Normalized,
            Add,
            Subtract,
            Multiply,
            ScaleLeft,
            Divide,
            Dot,
            Cross,
            Distance,
            Min,
            Max,
            Lerp,
            MoveTowards,
        }

        /// <summary>What a vector operation's info resolves to, kept on the info.</summary>
        internal sealed class VectorOpPlan
        {
            internal readonly VectorOperation operation;
            internal readonly bool integer;
            internal readonly bool color;
            /// <summary>The components the kind has.</summary>
            internal readonly int count;
            /// <summary>The argument that is a number, or -1.</summary>
            internal readonly int scalarIndex;
            /// <summary>Whether the result is a vector or color, not a number.</summary>
            internal readonly bool yieldsVector;

            internal VectorOpPlan(VectorOperation operation, bool integer, bool color, int count, int scalarIndex)
            {
                this.operation = operation;
                this.integer = integer;
                this.color = color;
                this.count = count;
                this.scalarIndex = scalarIndex;
                yieldsVector = operation is not (VectorOperation.Magnitude or VectorOperation.SqrMagnitude
                    or VectorOperation.Dot or VectorOperation.Distance);
            }
        }

        /// <summary>What a vector expression evaluated to.</summary>
        private enum VectorShape : byte
        {
            Null,
            Scalar,
            Vector2,
            Vector3,
            Color,
        }

        private struct VectorComponents
        {
            internal double x, y, z, w;
            internal readonly double Get(int index) => index == 0 ? x : index == 1 ? y : index == 2 ? z : w;
            internal void Set(int index, double value)
            {
                if (index == 0)
                    x = value;
                else if (index == 1)
                    y = value;
                else if (index == 2)
                    z = value;
                else
                    w = value;
            }
        }
    }
}
