// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using NeoCompose.Runtime.Json;
using Unity.Collections.LowLevel.Unsafe;
using NeoCompose.Runtime.NeoScript;
using NeoCompose.Runtime.NeoScript.Hashing;
using NeoCompose.Runtime.NeoScript.Numerics;
using Newtonsoft.Json.Linq;
using JsonMember = NeoCompose.Runtime.Json.Member;

namespace NeoCompose.Runtime
{
    internal static class NeoDialogueActionEvaluator
    {
        internal static NeoScriptExecutionResult Execute(
            NeoClient client,
            FunctionWithReturnType action,
            NeoDialogueContext dialogueContext,
            INeoDialogueMemoryStore? memoryStore = null,
            INeoDialogueLogger? logger = null)
        {
            NSGetterEvaluator.Context ctx = NeoDialogueConditionEvaluator.RentContext(
                client,
                dialogueContext,
                memoryStore);
            var layout = action.scopeLayout ??= new NeoScriptScopeLayout(action);
            var scope = layout.RentScope();
            bool completed = false;
            try
            {
                scope["__this__"] = ctx.thisValue;
                scope["__root__"] = ctx.rootValue;
                scope["__context__"] = ctx.contextValue;
                var result = NeoScriptExecutor.Execute(
                    client,
                    action,
                    scope,
                    ctx,
                    NeoScriptExecutionOptions.ForDialogue(client, logger),
                    (terminal, _) => NeoScriptExecutor.ValidateStatementTerminal(
                        terminal,
                        "Dialogue action"));
                if (!result.IsPaused)
                {
                    completed = true;
                    client.ReturnDirectFunctionContext(ctx, result.ReturnValue);
                }
                return result;
            }
            finally
            {
                // A continuation can still own the scope and context.
                if (completed)
                    layout.ReturnScope(scope, client);
                else
                    layout.AbandonScope(scope);
            }
        }
    }

    /// <summary>
    /// Validates or marshals a completed body's terminal result. The frame
    /// context is passed in so NSFunctions can share one normalizer per
    /// resolved signature instead of closing over each invocation's context.
    /// </summary>
    internal delegate NeoScriptExecutionResult NeoScriptTerminalNormalizer(
        NeoScriptExecutionResult terminal,
        NSGetterEvaluator.Context ctx);

    /// <summary>
    /// Shared mutation-capable NeoScript executor. Getters, NSFunctions,
    /// setters, dialogue code actions, and collection callbacks supply their
    /// own scope/context while sharing write targets, calls, and deferred
    /// continuations.
    /// </summary>
    internal static partial class NeoScriptExecutor
    {
        internal static NeoScriptExecutionResult Execute(
            NeoClient client,
            FunctionWithReturnType body,
            Dictionary<string, object?> scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options = null,
            NeoScriptTerminalNormalizer? normalizeTerminal = null) =>
            Execute(client, body, new NeoScriptScope(scope), ctx, options,
                normalizeTerminal);

        internal static NeoScriptExecutionResult Execute(
            NeoClient client,
            FunctionWithReturnType body,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options = null,
            NeoScriptTerminalNormalizer? normalizeTerminal = null)
        {
            ValidateBodyForExecution(body, ctx.client);
            if (body.generator is not null)
                return NeoScriptExecutionResult.Completed(true, NSGetterEvaluator.CreateGenerator(body, scope, ctx));
            ctx.allocationTracker.EnterExecution();
            client.EnterScriptWrites();
            bool exited = false;
            ctx.trace.Push(body);
            // A nested call usually runs on its caller's context: an
            // unchanged field skips its write barrier.
            NSGetterEvaluator.Context? previousContext = client.ActiveScriptContext;
            if (!ReferenceEquals(previousContext, ctx))
                client.ActiveScriptContext = ctx;
            try
            {
                // A nested call of an immediate frame finds that frame's
                // handlers installed, so its body is one immediate block.
                NeoScriptExecutionResult result = options is { AllowDeferredFunctionCalls: false, immediateHandlers: { } handlers }
                    && ReferenceEquals(ctx.expressionHandlers, handlers)
                    ? ExecuteImmediateBlock(client, body.instructions, body.typeInfo, scope, ctx, options, ctx, out _)
                    : ExecuteInstructions(
                        client,
                        body.instructions,
                        body.typeInfo,
                        scope,
                        ctx,
                        0,
                        null,
                        options);
                if (result.IsPaused)
                {
                    scope.AttachDetachedBindings(ctx);
                    // Only a suspended body needs continuation state; the
                    // synchronous path completes without capturing anything.
                    return new SuspendedExecution(client, body, ctx, normalizeTerminal)
                        .Continue(result).WithTrace(ctx.trace);
                }
                return CompleteExecution(
                    client, body, ctx, normalizeTerminal, result, ref exited);
            }
            catch (Exception error)
            {
                Exception failure = NSGetterEvaluator.NormalizeError(error, ctx);
                ctx.trace.Attach(failure);
                if (failure is NSGetterRuntimeError scriptError)
                    ctx.allocationTracker.MarkEscaped(scriptError.Payload.Value, ctx);
                if (!exited)
                    ctx.allocationTracker.ExitExecution(client, ctx, default);
                throw failure;
            }
            finally
            {
                ctx.trace.Pop();
                if (!ReferenceEquals(client.ActiveScriptContext, previousContext))
                    client.ActiveScriptContext = previousContext;
                client.ExitScriptWrites();
            }
        }

        internal static object? RunInnerBlock(NeoClient client, FunctionWithReturnType body, NeoScriptScope scope,
            NSGetterEvaluator.Context ctx, NeoScriptExecutionOptions options, NeoScriptTerminalNormalizer terminal, out bool returnedFromLoop)
        {
            returnedFromLoop = false;
            ValidateBodyForExecution(body, client);
            ctx.trace.Push(body);
            try
            {
                var r = body.ReturnExpression is Pointer expression ?
                    ReturnResult(Eval(expression, scope, ctx), body.typeInfo, ctx) :
                    ExecuteImmediateBlock(client, body.instructions, body.typeInfo, scope, ctx, options, ctx, out returnedFromLoop);
                if (r.IsFailed)
                    throw r.Failure!;
                if (r.IsPaused || r.IsBreak || r.IsContinue)
                    throw new NSGetterRuntimeError("Unexpected control transfer");
                return terminal(r, ctx).ReturnValue;
            }
            catch (Exception error)
            {
                Exception failure = NSGetterEvaluator.NormalizeError(error, ctx);
                ctx.trace.Attach(failure);
                if (failure is NSGetterRuntimeError scriptError)
                    ctx.allocationTracker.MarkEscaped(scriptError.Payload.Value, ctx);
                throw failure;
            }
            finally
            {
                ctx.trace.Pop();
            }
        }

        /// <summary>
        /// <see cref="Execute"/> for a body whose
        /// <see cref="FunctionWithReturnType.returnExpression"/> is set, on a
        /// context whose frame already holds the immediate handlers of
        /// <paramref name="options"/>. The expression evaluates here instead
        /// of in a statement block. Every step, and every error and
        /// suspension path, is the one Execute takes for that body.
        /// </summary>
        /// <returns>
        /// True with the returned value; false when the return suspended,
        /// with the result Execute returns then.
        /// </returns>
        internal static bool TryExecuteReturnExpression(
            NeoClient client,
            FunctionWithReturnType body,
            Pointer expression,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions options,
            bool bareResult,
            out object? value,
            out NeoScriptExecutionResult suspendedResult)
        {
            ValidateBodyForExecution(body, client);
            ctx.allocationTracker.EnterExecution();
            client.EnterScriptWrites();
            bool exited = false;
            ctx.trace.Push(body);
            NSGetterEvaluator.Context? previousContext = client.ActiveScriptContext;
            if (!ReferenceEquals(previousContext, ctx))
                client.ActiveScriptContext = ctx;
            double number = 0;
            try
            {
                try
                {
                    value = bareResult
                        && expression is OperationPointer { operation: ArithmeticOperation arithmetic }
                        && body.typeInfo is PrimitiveTypeInfo { type: MemberKind.Int or MemberKind.Float }
                        ? ReturnArithmetic(expression, arithmetic.arithmetic, body.typeInfo, scope, ctx, out number)
                        : CoerceReturnValue(Eval(expression, scope, ctx), body.typeInfo, ctx);
                }
                catch (NeoFunctionCallSuspended suspended)
                {
                    value = null;
                    suspendedResult = CompleteSuspendedReturn(client, body, scope, ctx, options, suspended, ref exited);
                    return false;
                }
                catch (Exception error) when (ctx.trace.Attach(error, body.instructions[0].source))
                {
                    throw;
                }
                // CompleteExecution for a returned value of a body with a
                // return type, which its terminal checks always accept.
                exited = true;
                // Only the outermost execution reads its terminal value, so
                // only there does a bare number need its box.
                NeoScriptExecutionResult result = !NSGetterEvaluator.ArithmeticValue.IsBare(value)
                    ? NeoScriptExecutionResult.Completed(true, value)
                    : ctx.allocationTracker.ActiveExecutionCount > 1
                        ? default
                        : NeoScriptExecutionResult.Completed(true, NSGetterEvaluator.Box(number));
                ctx.allocationTracker.ExitExecution(client, ctx, in result);
                suspendedResult = default;
            }
            catch (Exception error)
            {
                Exception failure = NSGetterEvaluator.NormalizeError(error, ctx);
                ctx.trace.Attach(failure);
                if (failure is NSGetterRuntimeError scriptError)
                    ctx.allocationTracker.MarkEscaped(scriptError.Payload.Value, ctx);
                if (!exited)
                    ctx.allocationTracker.ExitExecution(client, ctx, default);
                throw failure;
            }
            finally
            {
                ctx.trace.Pop();
                if (!ReferenceEquals(client.ActiveScriptContext, previousContext))
                    client.ActiveScriptContext = previousContext;
                client.ExitScriptWrites();
            }
            // Stored once nothing else of this frame runs: a commit or
            // effect above may evaluate another getter on this context.
            if (NSGetterEvaluator.ArithmeticValue.IsBare(value))
                ctx.returnedNumber = number;
            return true;
        }

        /// <summary>
        /// The value an Int or Float body returns from an arithmetic
        /// expression, as <see cref="CoerceReturnValue"/> leaves it: a number
        /// stays bare, rounded to 32 bits for a Float.
        /// </summary>
        private static object? ReturnArithmetic(
            Pointer expression,
            ArithmeticOpInfo info,
            TypeInfo returnType,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            out double number)
        {
            object? value = NSGetterEvaluator.EvaluateArithmeticPointer(expression, info, scope, ctx, out number);
            if (!NSGetterEvaluator.ArithmeticValue.IsBare(value))
                return CoerceReturnValue(NSGetterEvaluator.RuntimeCollection(value, ctx), returnType, ctx);
            if (returnType.type == MemberKind.Float)
                number = (double)(float)number;
            return value;
        }

        // What Execute does when its block's return statement suspends.
        private static NeoScriptExecutionResult CompleteSuspendedReturn(
            NeoClient client,
            FunctionWithReturnType body,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions options,
            NeoFunctionCallSuspended suspended,
            ref bool exited)
        {
            NeoScriptExecutionResult result = PauseAtInstruction(
                client, body.instructions, body.typeInfo, scope, ctx, 0, ExpressionResumeState.Immediate, suspended, options);
            if (result.IsPaused)
            {
                scope.AttachDetachedBindings(ctx);
                return new SuspendedExecution(client, body, ctx, null)
                    .Continue(result).WithTrace(ctx.trace);
            }
            return CompleteExecution(client, body, ctx, null, result, ref exited);
        }

        private static NeoScriptExecutionResult CompleteExecution(
            NeoClient client,
            FunctionWithReturnType body,
            NSGetterEvaluator.Context ctx,
            NeoScriptTerminalNormalizer? normalizeTerminal,
            NeoScriptExecutionResult result,
            ref bool exited)
        {
            if (result.IsFailed)
                throw result.Failure!;
            if (result.IsBreak || result.IsContinue)
            {
                throw new NSGetterRuntimeError(
                    $"NeoScript body ended with an unconsumed {result.Transfer.ToString().ToLowerInvariant()} transfer; its compiled IR is stale or corrupt.");
            }
            // Terminal marshalling may intentionally replace the CLR
            // value (for example, a receiver-generic Decimal number with
            // its canonical string). Allocation escape detection must
            // still inspect the evaluator's original row-backed object;
            // a copied List/Dictionary would otherwise lose its reverse
            // row identity and an empty returned constructor graph could
            // be reclaimed as though it never escaped.
            NeoScriptExecutionResult allocationTerminal = result;
            if (normalizeTerminal is null)
            {
                result = ValidateTerminalAgainstBody(body, result);
            }
            else
            {
                // NSFunctions resolve receiver-bound Generic return types
                // at invocation time. Their terminal callback is therefore
                // the authoritative validator/marshaller; validating the
                // unresolved compiled body type first would reject valid
                // closed invocations.
                result = normalizeTerminal(result, ctx);
            }
            exited = true;
            ctx.allocationTracker.ExitExecution(client, ctx, in allocationTerminal);
            return result;
        }

        /// <summary>
        /// Allocation-scope bookkeeping for a body that suspended on a
        /// deferred call: the scope exits exactly once, on the terminal
        /// continuation or on abandonment, whichever comes first.
        /// </summary>
        private sealed class SuspendedExecution
        {
            private readonly NeoClient client;
            private readonly FunctionWithReturnType body;
            private readonly NSGetterEvaluator.Context ctx;
            private readonly NeoScriptTerminalNormalizer? normalizeTerminal;
            private bool exited;

            internal SuspendedExecution(
                NeoClient client,
                FunctionWithReturnType body,
                NSGetterEvaluator.Context ctx,
                NeoScriptTerminalNormalizer? normalizeTerminal)
            {
                this.client = client;
                this.body = body;
                this.ctx = ctx;
                this.normalizeTerminal = normalizeTerminal;
            }

            internal NeoScriptExecutionResult Continue(NeoScriptExecutionResult result)
            {
                if (result.IsPaused)
                {
                    return result.Then(Continue).RecoverFailure(error =>
                    {
                        Exception failure = NSGetterEvaluator.NormalizeError(error, ctx);
                        if (failure is NSGetterRuntimeError scriptError)
                            ctx.allocationTracker.MarkEscaped(scriptError.Payload.Value, ctx);
                        Abandon(error);
                        throw failure;
                    }).ObserveFailure(Abandon);
                }
                try
                {
                    return CompleteExecution(
                        client, body, ctx, normalizeTerminal, result, ref exited);
                }
                catch
                {
                    Abandon(null);
                    throw;
                }
            }

            private void Abandon(Exception? _)
            {
                if (exited)
                    return;
                exited = true;
                ctx.allocationTracker.ExitExecution(client, ctx, default);
            }
        }

        /// <summary>
        /// Opens one collection-operator callback session: the body is
        /// validated once and allocation tracking spans every entry. The
        /// caller closes it by exiting the context's allocation tracker.
        /// </summary>
        internal static void EnterCallback(
            FunctionWithReturnType body,
            NSGetterEvaluator.Context ctx)
        {
            ValidateBodyForExecution(body, ctx.client);
            ctx.allocationTracker.EnterExecution();
        }

        /// <summary>
        /// Runs one entry of a session <see cref="EnterCallback"/> opened,
        /// with fresh expression replay state.
        /// </summary>
        internal static NeoScriptExecutionResult ExecuteCallback(
            NeoClient client,
            FunctionWithReturnType body,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions options)
        {
            NeoScriptExecutionResult result = ExecuteInstructions(
                client,
                body.instructions,
                body.typeInfo,
                scope,
                ctx,
                0,
                null,
                options);
            if (result.IsFailed)
            {
                throw result.Failure!;
            }
            if (result.IsPaused)
            {
                return result;
            }
            if (result.IsBreak || result.IsContinue)
            {
                throw new NSGetterRuntimeError(
                    $"NeoScript body ended with an unconsumed {result.Transfer.ToString().ToLowerInvariant()} transfer; its compiled IR is stale or corrupt.");
            }
            return ValidateTerminalAgainstBody(body, result);
        }

        /// <summary>
        /// The expression a callback body only returns, so an immediate
        /// callback evaluates it per entry without a statement frame, where
        /// nothing can suspend; null for any other body.
        /// </summary>
        internal static Pointer? CallbackExpression(FunctionWithReturnType body) =>
            body.instructions is { Length: 1 } instructions
            && instructions[0] is ReturnInstruction { pointer: { } returned }
            && !IsStatementBodyType(body.typeInfo)
                ? returned
                : null;

        /// <summary>The context an immediate frame's expressions run on.</summary>
        internal static NSGetterEvaluator.Context ImmediateExpressionContext(
            NeoClient client,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions options) =>
            ExpressionContextFor(client, ctx, ExpressionResumeState.Immediate, options);

        private static NeoScriptExecutionResult ReturnResult(object? returnValue, TypeInfo returnTypeInfo, NSGetterEvaluator.Context ctx) =>
            NeoScriptExecutionResult.Completed(
                returned: true,
                CoerceReturnValue(returnValue, returnTypeInfo, ctx));

        internal static object? CoerceReturnValue(object? returnValue, TypeInfo returnTypeInfo, NSGetterEvaluator.Context ctx)
        {
            // These types are no tuple, list, generic, float or decimal, so
            // the binding below returns every value unchanged.
            if (returnTypeInfo is PrimitiveTypeInfo { type: MemberKind.Int or MemberKind.Bool or MemberKind.String })
                return returnValue;
            if (returnTypeInfo.type == MemberKind.Decimal
                && returnValue is double or float or int or long or short)
            {
                return NSGetterEvaluator.CoerceDecimalOperand(
                    returnValue,
                    "return");
            }
            return NSGetterEvaluator.CoerceNumericBinding(returnValue, returnTypeInfo, "return", ctx);
        }

        /// <summary>
        /// Every executed body must be stamped with exactly
        /// <see cref="FunctionWithReturnType.CurrentCompilerRevision"/>. The
        /// deployment recompiles its whole fleet on every revision bump, so a
        /// stale or missing stamp means the export and this SDK disagree about
        /// the IR contract rather than that an old-but-valid body is running.
        /// </summary>
        private static void ValidateBodyForExecution(
            FunctionWithReturnType body, NeoClient client)
        {
            if (body.compilerRevision is null)
            {
                throw new NeoScriptPreExecutionValidationError(
                    $"NeoScript body carries no compiler revision stamp; this SDK executes only revision {FunctionWithReturnType.CurrentCompilerRevision}. Run `neo pull` and `neo export` against a Neo Compose deployment at revision {FunctionWithReturnType.CurrentCompilerRevision}.");
            }
            if (body.compilerRevision.Value
                != FunctionWithReturnType.CurrentCompilerRevision)
            {
                throw new NeoScriptPreExecutionValidationError(
                    $"NeoScript body is stamped compiler revision {body.compilerRevision.Value}; this SDK executes only revision {FunctionWithReturnType.CurrentCompilerRevision}. Run `neo pull` and `neo export` against a deployment at revision {FunctionWithReturnType.CurrentCompilerRevision}, or install the SDK release that matches the export.");
            }
            // A body without instructions has nothing below to validate.
            Instruction[] instructions = body.instructions;
            if (ReferenceEquals(body.validatedInstructions, instructions)
                && (body.generator is null || ReferenceEquals(body.validatedSequenceSchema, client.SchemaResolution)))
                return;
            ValidateSequenceMetadata(body, client);
            body.validatedSequenceSchema = client.SchemaResolution;
            ValidateControlFlowInstructionMetadata(instructions);
            body.returnExpression = body.generator is null && body.typeInfo is not null
                ? CallbackExpression(body)
                : null;
            body.pureGetterSchema = null;
            body.validatedInstructions = instructions;
        }

        private static void ValidateControlFlowInstructionMetadata(
            Instruction[]? instructions, bool inFinally = false, int breakDepth = 0, int loopDepth = 0, bool canRethrow = false)
        {
            if (instructions is null)
            {
                throw new NeoScriptPreExecutionValidationError(
                    "NeoScript body is missing its instructions; its compiled IR is stale or corrupt.");
            }
            foreach (Instruction? instruction in instructions)
            {
                if (instruction is null)
                {
                    throw new NeoScriptPreExecutionValidationError(
                        "NeoScript body contains a null instruction; its compiled IR is stale or corrupt.");
                }
                switch (instruction)
                {
                    case ReturnInstruction when inFinally:
                        throw new NeoScriptPreExecutionValidationError("Return cannot leave finally.");
                    case BreakInstruction when inFinally && breakDepth == 0:
                        throw new NeoScriptPreExecutionValidationError("Break cannot leave finally.");
                    case ContinueInstruction when inFinally && loopDepth == 0:
                        throw new NeoScriptPreExecutionValidationError("Continue cannot leave finally.");
                    case RethrowInstruction when !canRethrow:
                        throw new NeoScriptPreExecutionValidationError("Rethrow requires a catch with no intervening finally.");
                    case IfInstruction conditional:
                        foreach (ConditionalBranch branch in conditional.branches
                            ?? Array.Empty<ConditionalBranch>())
                        {
                            ValidateControlFlowInstructionMetadata(
                                branch?.instructions, inFinally, breakDepth, loopDepth, canRethrow);
                        }
                        if (conditional.elseInstructions is not null)
                        {
                            ValidateControlFlowInstructionMetadata(
                                conditional.elseInstructions, inFinally, breakDepth, loopDepth, canRethrow);
                        }
                        break;
                    case WhileInstruction loop:
                        ValidateWhileInstructionMetadata(loop);
                        ValidateControlFlowInstructionMetadata(loop.instructions, inFinally, breakDepth + 1, loopDepth + 1, canRethrow);
                        break;
                    case ForInstruction loop:
                        ValidateForInstructionMetadata(loop);
                        ValidateControlFlowInstructionMetadata(new[] { loop.iterator }, inFinally, breakDepth + 1, loopDepth + 1, canRethrow);
                        ValidateControlFlowInstructionMetadata(loop.instructions, inFinally, breakDepth + 1, loopDepth + 1, canRethrow);
                        break;
                    case ForEachInstruction loop:
                        ValidateForEachInstructionMetadata(loop);
                        ValidateControlFlowInstructionMetadata(loop.instructions, inFinally, breakDepth + 1, loopDepth + 1, canRethrow);
                        break;
                    case SwitchInstruction switchInstruction:
                        ValidateSwitchInstructionMetadata(switchInstruction);
                        foreach (SwitchSection section in switchInstruction.sections)
                        {
                            ValidateControlFlowInstructionMetadata(
                                section.instructions, inFinally, breakDepth + 1, loopDepth, canRethrow);
                        }
                        if (switchInstruction.defaultInstructions is not null)
                        {
                            ValidateControlFlowInstructionMetadata(
                                switchInstruction.defaultInstructions, inFinally, breakDepth + 1, loopDepth, canRethrow);
                        }
                        break;
                    case TryInstruction tryInstruction:
                        ValidateTryInstructionMetadata(tryInstruction);
                        ValidateControlFlowInstructionMetadata(
                            tryInstruction.instructions, inFinally, breakDepth, loopDepth, canRethrow);
                        if (tryInstruction.finallyInstructions is not null)
                            ValidateControlFlowInstructionMetadata(tryInstruction.finallyInstructions, true);
                        foreach (CatchClause clause in tryInstruction.catches)
                        {
                            ValidateControlFlowInstructionMetadata(
                                clause.instructions, inFinally, breakDepth, loopDepth, true);
                        }
                        break;
                }
            }
        }

        private static NeoScriptExecutionResult ValidateTerminalAgainstBody(
            FunctionWithReturnType body,
            NeoScriptExecutionResult execution)
        {
            TypeInfo returnType = body.typeInfo
                ?? throw new NSGetterRuntimeError(
                    "NeoScript body is missing its compiled return type.");
            if (IsStatementBodyType(returnType))
            {
                if (execution.ReturnValue is not null)
                {
                    throw new NSGetterRuntimeError(
                        "Void NeoScript body returned a value; its compiled IR is stale or corrupt.");
                }
                return execution;
            }
            if (!execution.Returned)
            {
                throw new NSGetterRuntimeError(
                    "NeoScript body ended without returning a value; its compiled IR is stale or corrupt.");
            }
            // Ordinary evaluator frames may carry a Neo row id as their
            // internal representation for a declared Class/List/Dictionary
            // return. Public NSFunction boundaries supply normalizeTerminal,
            // which performs the authoritative runtime validation/marshalling
            // against the resolved signature before allocation cleanup.
            return execution;
        }

        private static bool IsStatementBodyType(TypeInfo? returnType) =>
            returnType is VoidTypeInfo
            || returnType?.type == MemberKind.Void
            // Existing action/setter IR uses Null as its statement-body
            // result marker. Preserve fallthrough for that wire shape;
            // NSGetterEvaluator still enforces an explicit return at the
            // getter boundary after allocation cleanup.
            || returnType?.type == MemberKind.Null;

        /// <summary>
        /// Setters and dialogue actions are statement bodies. Their compiled
        /// <see cref="FunctionWithReturnType.typeInfo"/> historically carries
        /// Null or the property's value type rather than Void, so falling off
        /// the end is successful. A non-null terminal value is nevertheless
        /// stale/corrupt IR and must be rejected before constructor allocation
        /// cleanup decides that the value escaped.
        /// </summary>
        internal static NeoScriptExecutionResult ValidateStatementTerminal(
            NeoScriptExecutionResult execution,
            string subject)
        {
            if (execution.IsPaused)
            {
                throw new InvalidOperationException(
                    $"{subject} terminal normalization received a paused execution.");
            }
            if (execution.ReturnValue is not null)
            {
                throw new NSGetterRuntimeError(
                    $"{subject} returned a value; its compiled IR is stale or corrupt.");
            }
            return execution;
        }

        private static NeoScriptExecutionResult ExecuteInstructions(
            NeoClient client,
            Instruction[] instructions,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            int startIndex,
            ExpressionResumeState? resumeState,
            NeoScriptExecutionOptions? options,
            NSGetterEvaluator.Context? immediateContext = null,
            int endIndex = int.MaxValue)
        {
            // Immediate frames record nothing, so every block of one frame can
            // share a single expression context and resume state.
            bool immediate = resumeState is null && options?.AllowDeferredFunctionCalls != true;
            ExpressionResumeState expressionState;
            NSGetterEvaluator.Context actionCtx;
            bool pendingFrame = false;
            if (immediateContext is not null)
            {
                // A nested block of an immediate frame: the enclosing block
                // already resolved the frame's context.
                expressionState = ExpressionResumeState.Immediate;
                actionCtx = immediateContext;
            }
            else if (immediate
                && options is not null
                && options.immediateHandlers is not null
                && ReferenceEquals(ctx.expressionHandlers, options.immediateHandlers))
            {
                // The caller's frame already installed the shared immediate
                // handlers for these options, so this frame (a nested call
                // or statement block) is its own expression context.
                expressionState = ExpressionResumeState.Immediate;
                actionCtx = ctx;
            }
            else if (immediate
                && ReferenceEquals(ctx.immediateExpressionSource, ctx)
                && ReferenceEquals(ctx.immediateExpressionOptions, options)
                && ctx.immediateExpressionContext is { } cachedCtx
                && ReferenceEquals(cachedCtx.client, client)
                && ctx.immediateExpressionState is ExpressionResumeState cachedState)
            {
                expressionState = cachedState;
                actionCtx = cachedCtx;
            }
            else if (!immediate && resumeState is null)
            {
                // A deferred frame records nothing until an instruction can
                // call, so it builds its recording context there: the
                // instructions before it run on the context as is.
                expressionState = ExpressionResumeState.Immediate;
                actionCtx = ctx;
                pendingFrame = true;
            }
            else
            {
                expressionState = resumeState ?? ExpressionResumeState.Immediate;
                actionCtx = BuildExpressionContext(client, ctx, expressionState, options);
                if (immediate)
                {
                    ctx.immediateExpressionSource = ctx;
                    ctx.immediateExpressionContext = actionCtx;
                    ctx.immediateExpressionState = expressionState;
                    ctx.immediateExpressionOptions = options;
                }
            }
            int i = startIndex;
            try
            {
                for (; i < instructions.Length && i < endIndex; i++)
                {
                    var instruction = instructions[i];
                    if (pendingFrame && instruction.MayCall)
                    {
                        pendingFrame = false;
                        expressionState = new ExpressionResumeState();
                        actionCtx = BuildExpressionContext(client, ctx, expressionState, options);
                    }
                    // A callSiteId identifies a source location, not one dynamic
                    // invocation. Reset only the per-attempt occurrence counters
                    // so repeated calls from a collection lambda receive stable
                    // frame keys while completed results survive a replay.
                    expressionState.BeginInstructionAttempt();
                    switch (instruction.code)
                    {
                        case InstructionCode.Debug:
                            {
                                var debug = (DebugInstruction)instruction;
                                object? condition = debug.condition is null ? false : NSGetterEvaluator.EvaluatePointer(debug.condition, scope, actionCtx);
                                object? message = NSGetterEvaluator.EvaluatePointer(debug.message, scope, actionCtx);
                                if (debug.severity == NeoScriptDebugSeverity.Assert && condition is not bool)
                                    throw new NSGetterRuntimeError("Debug.Assert requires a bool condition.");
                                if (condition is not true && ctx.DebugSink is { } sink)
                                {
                                    ctx.trace.Position(instruction.source);
                                    var debugEvent = new NeoScriptDebugEvent(debug.severity, NSGetterEvaluator.FormatDebugValue(message, debug.messageType, ctx), ctx.trace.Snapshot());
                                    try
                                    {
                                        sink(debugEvent);
                                    }
                                    catch
                                    {
                                        // Logging cannot change script execution.
                                    }
                                }
                                break;
                            }
                        case InstructionCode.Variable:
                            DeclareLocal((VariableInstruction)instruction, scope, actionCtx);
                            break;
                        case InstructionCode.If:
                            {
                                NeoScriptExecutionResult branchResult = ExecuteIf(client, (IfInstruction)instruction, returnTypeInfo,
                                    scope, ctx, options, actionCtx, immediate ? actionCtx : null);
                                if (branchResult.IsPaused)
                                    return ResumeInstructionsAfter(client, instructions, returnTypeInfo, scope, ctx, i + 1, options, branchResult, consumeTerminal: false);
                                if (!branchResult.IsFallthrough)
                                    return branchResult;
                                break;
                            }
                        case InstructionCode.Return:
                            {
                                var returnInstruction = (ReturnInstruction)instruction;
                                return ReturnResult(
                                    returnInstruction.pointer is null
                                        ? null
                                        : Eval(returnInstruction.pointer, scope, actionCtx),
                                    returnTypeInfo, actionCtx);
                            }
                        case InstructionCode.Throw:
                            throw NSGetterEvaluator.AuthoredError(Eval(((ThrowInstruction)instruction).pointer, scope, actionCtx), actionCtx);
                        case InstructionCode.Rethrow:
                            if (ctx.caughtError is not { } original)
                                throw new NeoScriptPreExecutionValidationError("Rethrow requires an active catch.");
                            original.Payload.Searched = false;
                            original.Payload.Selection = null;
                            throw original;
                        case InstructionCode.Assign:
                            {
                                var assign = (AssignInstruction)instruction;
                                // A local write returns nothing, so it skips
                                // the result a setter's write may carry.
                                if (assign.bindings is null && assign.target.pointer is VariablePointer local)
                                {
                                    AssignLocal(assign, local, scope, actionCtx);
                                    break;
                                }
                                NeoScriptExecutionResult nestedSetter = ExecuteAssign(
                                    client,
                                    assign,
                                    scope,
                                    actionCtx,
                                    options);
                                if (nestedSetter.IsPaused || nestedSetter.Returned)
                                {
                                    return ResumeInstructionsAfter(client, instructions, returnTypeInfo, scope, ctx, i + 1, options, nestedSetter, consumeTerminal: true);
                                }
                                break;
                            }
                        case InstructionCode.ChangeListener:
                            {
                                var subscription = (ChangeListenerInstruction)instruction;
                                if (subscription.target.kind == "static")
                                {
                                    NeoDelegateValue? handler = subscription is ChangeListenerEditInstruction staticEdit
                                        ? ResolveListenerTarget(Eval(staticEdit.listener, scope, actionCtx), "OnChanged") : null;
                                    client.EditStaticChangeListener(subscription.target.memberId, subscription.target.typeInfo,
                                        handler, subscription is AddChangeListenerInstruction, actionCtx);
                                    break;
                                }
                                object? owner = Eval(subscription.target.owner!, scope, actionCtx);
                                string ownerId = NSGetterEvaluator.FindRowIdByReference(owner, actionCtx)
                                    ?? throw new NSGetterRuntimeError("A listener owner must have a logical value identity.");
                                NeoValueOwnership ownership = NSGetterEvaluator.FindRowOwnershipByReference(owner, actionCtx)
                                    ?? throw new NSGetterRuntimeError($"Listener owner '{ownerId}' has no runtime residency.");
                                if (subscription is not ChangeListenerEditInstruction edit)
                                {
                                    client.ClearMemberChangeListeners(ownerId, ownership, subscription.target.memberId,
                                        subscription.target.typeInfo);
                                    break;
                                }
                                NeoDelegateValue listener = ResolveListenerTarget(Eval(edit.listener, scope, actionCtx), "OnChanged");
                                client.EditMemberChangeListener(ownerId, ownership, subscription.target.memberId,
                                    subscription.target.typeInfo, listener, instruction is AddChangeListenerInstruction);
                                break;
                            }
                        case InstructionCode.ActionListener:
                            ExecuteActionListener(
                                client,
                                (ActionListenerInstruction)instruction,
                                scope,
                                actionCtx);
                            break;
                        case InstructionCode.CollectionCall:
                            ExecuteCollectionCall(client, (CollectionCallInstruction)instruction, scope, actionCtx, expressionState, i);
                            break;
                        case InstructionCode.FunctionCall:
                            Eval(((FunctionCallInstruction)instruction).call, scope, actionCtx);
                            break;
                        case InstructionCode.While:
                            {
                                NeoScriptExecutionResult loopResult = ExecuteWhile(
                                    client,
                                    (WhileInstruction)instruction,
                                    returnTypeInfo,
                                    scope,
                                    ctx,
                                    options,
                                    immediate ? actionCtx : null);
                                if (loopResult.IsPaused)
                                    return ResumeInstructionsAfter(client, instructions, returnTypeInfo, scope, ctx, i + 1, options, loopResult, consumeTerminal: false);
                                if (!loopResult.IsFallthrough)
                                    return loopResult;
                                break;
                            }
                        case InstructionCode.For:
                            {
                                NeoScriptExecutionResult loopResult = ExecuteFor(
                                    client,
                                    (ForInstruction)instruction,
                                    returnTypeInfo,
                                    scope,
                                    ctx,
                                    options,
                                    immediate ? actionCtx : null);
                                if (loopResult.IsPaused)
                                    return ResumeInstructionsAfter(client, instructions, returnTypeInfo, scope, ctx, i + 1, options, loopResult, consumeTerminal: false);
                                if (!loopResult.IsFallthrough)
                                    return loopResult;
                                break;
                            }
                        case InstructionCode.ForEach:
                            {
                                NeoScriptExecutionResult loopResult = ExecuteForEach(
                                    client,
                                    (ForEachInstruction)instruction,
                                    returnTypeInfo,
                                    scope,
                                    ctx,
                                    options,
                                    immediate ? actionCtx : null);
                                if (loopResult.IsPaused)
                                    return ResumeInstructionsAfter(client, instructions, returnTypeInfo, scope, ctx, i + 1, options, loopResult, consumeTerminal: false);
                                if (!loopResult.IsFallthrough)
                                    return loopResult;
                                break;
                            }
                        case InstructionCode.Switch:
                            {
                                NeoScriptExecutionResult switchResult = ExecuteSwitch(
                                    client,
                                    (SwitchInstruction)instruction,
                                    returnTypeInfo,
                                    scope,
                                    ctx,
                                    options);
                                if (switchResult.IsPaused)
                                    return ResumeInstructionsAfter(client, instructions, returnTypeInfo, scope, ctx, i + 1, options, switchResult, consumeTerminal: false);
                                if (!switchResult.IsFallthrough)
                                    return switchResult;
                                break;
                            }
                        case InstructionCode.Try:
                            {
                                NeoScriptExecutionResult tryResult = ExecuteTry(
                                    client,
                                    (TryInstruction)instruction,
                                    returnTypeInfo,
                                    scope,
                                    ctx,
                                    options);
                                if (tryResult.IsPaused)
                                    return ResumeInstructionsAfter(client, instructions, returnTypeInfo, scope, ctx, i + 1, options, tryResult, consumeTerminal: false);
                                if (!tryResult.IsFallthrough)
                                    return tryResult;
                                break;
                            }
                        case InstructionCode.Break:
                            return NeoScriptExecutionResult.Control(
                                NeoScriptControlTransfer.Break);
                        case InstructionCode.Continue:
                            return NeoScriptExecutionResult.Control(
                                NeoScriptControlTransfer.Continue);
                        default:
                            throw new NSGetterRuntimeError(
                                $"Unknown instruction kind {NeoDiagnostic.NameOf(instruction)}");
                    }
                }
            }
            // One region for the frame: per-instruction regions bloat every
            // dispatch's frame. Loops, switch and try pause through their own
            // state, so a suspension escaping one keeps propagating.
            catch (NeoFunctionCallSuspended suspended) when (PausesAtInstruction(instructions[i]))
            {
                return PauseAtInstruction(client, instructions, returnTypeInfo, scope, ctx, i, expressionState, suspended, options);
            }
            catch (Exception error) when (ctx.trace.Attach(error, instructions[i].source))
            {
                throw;
            }
            return NeoScriptExecutionResult.Completed(returned: false, returnValue: null);
        }

        private static void DeclareLocal(VariableInstruction variable, NeoScriptScope scope, NSGetterEvaluator.Context ctx)
        {
            if (!scope.MaterializesRoot && ctx.expressionHandlers is ImmediateHandlers && !NeoClient.TracksLocalTaint
                && variable.variable.typeInfo is ClassTypeInfo && variable.variable.pointer is ObjectInitializerPointer initializer
                && !ctx.IsEvaluatingInitializer && !ctx.client.IsReplayingVirtualInstance && !ctx.client.IsPreparingVariant
                && NeoGeneratedTypesSupport.ConstructorForInitializer(initializer, scope, ctx) is { } ctor)
            {
                var instance = NeoGeneratedTypesSupport.InitializeSimple(ctor, scope, ctx);
                scope.SetEvaluationValue(variable.variable, instance, 0);
                return;
            }
            if (variable.vectorLane >= 0 && TryDeclareVector(variable, scope, ctx))
                return;
            double number = 0;
            // A delegate local the body only calls may take the site's last
            // method group copy: no one can compare it by reference.
            if (variable.variable.pointer is not ValuePointer { valueTemplate: NeoDelegateValue }
                || scope.VectorDeclarationSlot(variable.variable) < 0
                || !NSGetterEvaluator.TryEvalReusedMemberTarget(variable.variable.pointer, ctx, out object? value))
            {
                value = EvaluateLocal(
                    variable.variable.pointer,
                    variable.variable.id,
                    scope,
                    ctx,
                    out number);
            }
            // The usual local: a number, which no binding coerces but to its width.
            if (NSGetterEvaluator.ArithmeticValue.IsBare(value))
            {
                MemberKind kind = variable.variable.typeInfo.type;
                if (kind != MemberKind.Decimal)
                {
                    scope.SetNumber(variable.variable, kind == MemberKind.Float ? (float)number : number, value!);
                    return;
                }
            }
            CoerceLocalNumeric(ref value, ref number, variable.variable.typeInfo, ctx);
            value = NSGetterEvaluator.DeclaredRuntimeSet(value, variable.variable.typeInfo, ctx);
            scope.SetEvaluationValue(variable.variable, value, number);
        }

        /// <summary>
        /// Declares a vector local from a vector constructor or operation by
        /// writing the result into the buffer the local's slot owns, which
        /// only that slot can hold (<see cref="NeoScriptScope.VectorDeclarationSlot"/>).
        /// A vector or color binding is not coerced, so this stores what the
        /// general path would. A tuple local from a plain tuple literal
        /// (<see cref="NSGetterEvaluator.IsPlainTupleLiteral"/>) fills its
        /// owned tuple the same way. False, having evaluated nothing, when
        /// the general path must run.
        /// </summary>
        private static bool TryDeclareVector(VariableInstruction instruction, NeoScriptScope scope, NSGetterEvaluator.Context ctx)
        {
            Variable variable = instruction.variable;
            if (instruction.vectorLane == 0)
                instruction.vectorLane = DeclarationLane(variable);
            if (instruction.vectorLane < 0)
                return false;
            int slot = scope.VectorDeclarationSlot(variable);
            if (slot < 0)
                return false;
            if (instruction.vectorLane == 2)
            {
                // A tuple binds as it is built (IsPlainTupleLiteral).
                var literal = (FunctionPointer)variable.pointer;
                NSGetterEvaluator.EvalTupleInto(literal, ((TupleCreateFunction)literal.function).info, scope, ctx, ref scope.OwnedVector(slot));
                scope.StoreOwnedVector(slot);
                return true;
            }
            if (!NSGetterEvaluator.TryEvalVectorInto(variable.pointer, scope, ctx, ref scope.OwnedVector(slot), out bool buffered, out object? value))
                return false;
            if (buffered)
            {
                scope.StoreOwnedVector(slot);
                return true;
            }
            double number = 0;
            CoerceLocalNumeric(ref value, ref number, variable.typeInfo, ctx);
            value = NSGetterEvaluator.DeclaredRuntimeSet(value, variable.typeInfo, ctx);
            scope.SetEvaluationValue(variable, value, number);
            return true;
        }

        private static sbyte DeclarationLane(Variable variable)
        {
            if (IsVectorLane(variable.typeInfo, variable.pointer))
                return 1;
            if (variable.pointer is FunctionPointer { function: TupleCreateFunction tuple }
                && NSGetterEvaluator.IsPlainTupleLiteral(variable.typeInfo, tuple.info))
            {
                return 2;
            }
            return -1;
        }

        /// <summary>
        /// Assigns a vector local a vector constructor or operation as
        /// <see cref="TryDeclareVector"/> declares one, into the slot
        /// <see cref="NeoScriptScope.Assign"/> would store into. False,
        /// having evaluated nothing, when the general path must run.
        /// </summary>
        private static bool TryAssignVector(
            AssignInstruction instruction,
            VariablePointer variablePointer,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx)
        {
            if (instruction.vectorLane == 0)
            {
                instruction.vectorLane = instruction.bindings is null
                    && !IsReadOnly(instruction.target)
                    && IsVectorLane(instruction.target.typeInfo, instruction.pointer)
                        ? (sbyte)1
                        : (sbyte)-1;
            }
            if (instruction.vectorLane < 0)
                return false;
            NeoScriptScope? holder = scope.VectorAssignmentHolder(variablePointer);
            if (holder is null)
                return false;
            int slot = variablePointer.runtimeBinding!.Slot;
            if (!NSGetterEvaluator.TryEvalVectorInto(instruction.pointer, scope, ctx, ref holder.OwnedVector(slot), out bool buffered, out object? value))
                return false;
            if (buffered)
            {
                holder.StoreOwnedVector(slot);
                return true;
            }
            double number = 0;
            CoerceLocalNumeric(ref value, ref number, instruction.target.typeInfo, ctx);
            scope.Assign(variablePointer, value, number);
            return true;
        }

        /// <summary>
        /// Whether a binding of <paramref name="type"/> keeps a vector or
        /// color as it is (no coercion applies to it) and
        /// <paramref name="pointer"/> evaluates one to components: a vector
        /// constructor, or an operation that cannot yield null.
        /// </summary>
        private static bool IsVectorLane(TypeInfo type, Pointer pointer) =>
            type.type is MemberKind.Vector2 or MemberKind.Vector3 or MemberKind.Vector2Int or MemberKind.Vector3Int or MemberKind.Color
            && pointer is FunctionPointer { function: VectorConstructorFunction or VectorOpFunction { info: { optional: not true } } };

        /// <summary>The first branch whose test holds, else the else block; a fallthrough when neither runs.</summary>
        /// <param name="immediateContext">The frame's expression context when it is immediate.</param>
        private static NeoScriptExecutionResult ExecuteIf(
            NeoClient client,
            IfInstruction instruction,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options,
            NSGetterEvaluator.Context actionCtx,
            NSGetterEvaluator.Context? immediateContext)
        {
            foreach (var branch in instruction.branches)
            {
                if (EvaluateBoolean(branch.expression, scope, actionCtx))
                    return ExecuteBlock(client, branch.instructions, returnTypeInfo, scope, ctx, options, immediateContext);
            }
            return instruction.elseInstructions is null
                ? NeoScriptExecutionResult.Completed(returned: false, returnValue: null)
                : ExecuteBlock(client, instruction.elseInstructions, returnTypeInfo, scope, ctx, options, immediateContext);
        }

        /// <summary>A nested block of a frame, from its first instruction.</summary>
        /// <param name="immediateContext">The frame's expression context when it is immediate.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static NeoScriptExecutionResult ExecuteBlock(
            NeoClient client,
            Instruction[] instructions,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options,
            NSGetterEvaluator.Context? immediateContext) =>
            immediateContext is null
                ? ExecuteInstructions(client, instructions, returnTypeInfo, scope, ctx, 0, null, options)
                : ExecuteImmediateBlock(client, instructions, returnTypeInfo, scope, ctx, options, immediateContext, out _);

        /// <summary>
        /// <see cref="ExecuteInstructions"/> for a whole block of an immediate
        /// frame, which records nothing and shares one expression context. It
        /// dispatches the commonest instructions on a small frame and hands
        /// each other one to <see cref="ExecuteInstructions"/> as a block of
        /// its own. That frame holds every instruction's locals, and Mono
        /// zeroes them on each entry.
        /// </summary>
        private static NeoScriptExecutionResult ExecuteImmediateBlock(
            NeoClient client,
            Instruction[] instructions,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options,
            NSGetterEvaluator.Context actionCtx, out bool returnedFromLoop)
        {
            returnedFromLoop = false;
            int i = 0;
            try
            {
                for (; i < instructions.Length; i++)
                {
                    Instruction instruction = instructions[i];
                    NeoScriptExecutionResult result;
                    switch (instruction.code)
                    {
                        case InstructionCode.Variable:
                            DeclareLocal((VariableInstruction)instruction, scope, actionCtx);
                            continue;
                        case InstructionCode.Assign:
                            {
                                var assign = (AssignInstruction)instruction;
                                if (assign.bindings is null && assign.target.pointer is VariablePointer local)
                                {
                                    // A counter's step, as in a for loop's iterator.
                                    if (assign.step <= 0
                                        || NSGetterEvaluator.HasActiveSort(actionCtx)
                                        || !scope.TryStepOwnNumber(local, assign.stepBy))
                                    {
                                        AssignLocal(assign, local, scope, actionCtx);
                                    }
                                    continue;
                                }
                                var setter = ExecuteAssign(client, assign, scope, actionCtx, options);
                                if (setter.IsPaused || setter.Returned)
                                    return ResumeInstructionsAfter(client, instructions, returnTypeInfo, scope, ctx, i + 1, options, setter, consumeTerminal: true);
                                continue;
                            }
                        case InstructionCode.CollectionCall:
                            ExecuteCollectionCall(client, (CollectionCallInstruction)instruction, scope, actionCtx, ExpressionResumeState.Immediate, i);
                            continue;
                        case InstructionCode.Switch:
                            result = ExecuteSwitch(client, (SwitchInstruction)instruction, returnTypeInfo, scope, ctx, options);
                            if (result.IsPaused)
                                return ResumeInstructionsAfter(client, instructions, returnTypeInfo, scope, ctx, i + 1, options, result, consumeTerminal: false);
                            break;
                        case InstructionCode.ForEach:
                            result = ExecuteForEach(client, (ForEachInstruction)instruction, returnTypeInfo, scope, ctx, options, actionCtx);
                            returnedFromLoop = result.Returned;
                            if (result.IsPaused)
                                return ResumeInstructionsAfter(client, instructions, returnTypeInfo, scope, ctx, i + 1, options, result, consumeTerminal: false);
                            break;
                        case InstructionCode.If:
                            if (instruction is IfInstruction { branches.Length: 1, elseInstructions: null } check &&
                                check.branches[0].expression is
                                {
                                    connective: null, condition:
                                    {
                                        plain: true, comparison: ComparisonOp.EqualTo, operand1: KeyOfPointer
                                        { keyOf: { pointer: VariablePointer instance, key: ValuePointer { primitive: "Ok" } } }, operand2: ValuePointer { primitive: bool desired }
                                    }
                                }
                                && scope.TryReadOwnValue(instance, out var holder) && holder is NeoPlacementOutcome reply && reply.Ok != desired)
                                continue;
                            result = ExecuteIf(client, (IfInstruction)instruction, returnTypeInfo, scope, ctx, options, actionCtx, actionCtx);
                            if (result.IsPaused)
                                return ResumeInstructionsAfter(client, instructions, returnTypeInfo, scope, ctx, i + 1, options, result, consumeTerminal: false);
                            break;
                        case InstructionCode.Return:
                            {
                                Pointer? returned = ((ReturnInstruction)instruction).pointer;
                                return ReturnResult(returned is null ? null : Eval(returned, scope, actionCtx), returnTypeInfo, actionCtx);
                            }
                        case InstructionCode.FunctionCall:
                            Eval(((FunctionCallInstruction)instruction).call, scope, actionCtx);
                            continue;
                        case InstructionCode.Break:
                            return NeoScriptExecutionResult.Control(NeoScriptControlTransfer.Break);
                        case InstructionCode.Continue:
                            return NeoScriptExecutionResult.Control(NeoScriptControlTransfer.Continue);
                        default:
                            // A pause in it already continues into the rest of this block.
                            result = ExecuteInstructions(client, instructions, returnTypeInfo, scope, ctx, i, null, options, actionCtx, i + 1);
                            break;
                    }
                    if (!result.IsFallthrough)
                        return result;
                }
            }
            catch (NeoFunctionCallSuspended suspended) when (PausesAtInstruction(instructions[i]))
            {
                return PauseAtInstruction(client, instructions, returnTypeInfo, scope, ctx, i, ExpressionResumeState.Immediate, suspended, options);
            }
            catch (Exception error) when (ctx.trace.Attach(error, instructions[i].source))
            {
                throw;
            }
            return NeoScriptExecutionResult.Completed(returned: false, returnValue: null);
        }

        private static NeoScriptExecutionResult ExecuteWhile(
            NeoClient client,
            WhileInstruction instruction,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options,
            NSGetterEvaluator.Context? immediateContext)
        {
            ValidateWhileInstructionMetadata(instruction);
            // Reused as a for loop's is: see ExecuteFor.
            var state = instruction.idleState as WhileExecutionState;
            if (state is null)
            {
                state = new WhileExecutionState(instruction, scope, options);
            }
            else
            {
                instruction.idleState = null;
                state.Begin(scope, options);
            }
            state.ImmediateContext = immediateContext;
            NeoScriptExecutionResult result = RunWhile(client, returnTypeInfo, scope, ctx, options, state);
            if (!result.IsPaused)
            {
                state.Park();
                instruction.idleState = state;
            }
            return result;
        }

        private static NeoScriptExecutionResult RunWhile(
            NeoClient client,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options,
            WhileExecutionState state)
        {
            // The handlers live here so the loop's frame has no exception
            // region and keeps its locals in registers.
            state.InCondition = false;
            try
            {
                return RunWhileCore(client, returnTypeInfo, scope, ctx, options, state);
            }
            catch (NeoFunctionCallSuspended suspended) when (state.InCondition)
            {
                state.DetachBodyScope();
                return PauseWhile(client, returnTypeInfo, scope, ctx, options, state, suspended);
            }
            catch
            {
                state.RestoreBinding(scope);
                throw;
            }
        }

        private static NeoScriptExecutionResult RunWhileCore(
            NeoClient client,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options,
            WhileExecutionState state)
        {
            WhileInstruction instruction = state.Instruction;
            NSGetterEvaluator.Context? immediateContext = state.ImmediateContext;
            Instruction[] body = instruction.instructions;
            NeoScriptScope? bodyScope = null;
            while (true)
            {
                if (state.CheckCondition)
                {
                    state.InCondition = true;
                    bool shouldEnter = EvaluateBoolean(
                        instruction.condition,
                        scope,
                        immediateContext ?? DeferredLoopContext(client, ctx, state.ExpressionState, options));
                    state.InCondition = false;
                    if (!shouldEnter)
                    {
                        state.RestoreBinding(scope);
                        return default;
                    }
                }
                bodyScope ??= state.EnsureBodyScope(scope, body, ref instruction.bodyLayout);
                NeoScriptExecutionResult result = ExecuteBlock(
                    client, body, returnTypeInfo, bodyScope, ctx, options, immediateContext);
                if (result.IsPaused)
                {
                    state.DetachBodyScope();
                    return ResumeWhileWhenCompleted(client, returnTypeInfo, scope, ctx, options, state, result);
                }
                state.ResetBodyScope();
                if (result.EndsLoop)
                {
                    state.RestoreBinding(scope);
                    return LoopTerminal(result);
                }
                state.NextCondition();
            }
        }

        // The pause paths live outside RunWhile for the reason a for loop's do.
        private static NeoScriptExecutionResult PauseWhile(
            NeoClient client,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options,
            WhileExecutionState state,
            NeoFunctionCallSuspended suspended) =>
            RestoreBindingOnFailure(
                PauseLoopExpression(
                    suspended,
                    state.ExpressionState,
                    options,
                    () => RunWhile(client, returnTypeInfo, scope, ctx, options, state)),
                state,
                scope);

        private static NeoScriptExecutionResult ResumeWhileWhenCompleted(
            NeoClient client,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options,
            WhileExecutionState state,
            NeoScriptExecutionResult result) =>
            RestoreBindingOnFailure(
                ThenWhenCompleted(result, completed =>
                {
                    state.ResetBodyScope();
                    if (completed.EndsLoop)
                    {
                        state.RestoreBinding(scope);
                        return LoopTerminal(completed);
                    }
                    state.NextCondition();
                    return RunWhile(client, returnTypeInfo, scope, ctx, options, state);
                }),
                state,
                scope);

        private static bool PausesAtInstruction(Instruction instruction) =>
            instruction.code is not (InstructionCode.While or InstructionCode.For or InstructionCode.ForEach or InstructionCode.Switch or InstructionCode.Try);

        private static void ValidateWhileInstructionMetadata(WhileInstruction instruction)
        {
            if (instruction.condition?.condition is null || instruction.instructions is null)
                throw new NeoScriptPreExecutionValidationError(
                    "NeoScript conditional loop contains malformed metadata; its compiled IR is stale or corrupt.");
        }

        private static NeoScriptExecutionResult ExecuteFor(
            NeoClient client,
            ForInstruction instruction,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options,
            NSGetterEvaluator.Context? immediateContext)
        {
            ValidateForInstructionMetadata(instruction);
            // A run that completes leaves its state unreferenced, so the
            // instruction keeps it for the next run; a paused run's state
            // belongs to its continuation.
            var state = instruction.idleState as ForExecutionState;
            if (state is null)
            {
                state = new ForExecutionState(instruction, scope, options);
            }
            else
            {
                // Claimed, so a recursive run of this loop builds its own.
                instruction.idleState = null;
                state.Begin(scope, options);
            }
            state.ImmediateContext = immediateContext;
            NeoScriptExecutionResult result = RunFor(client, returnTypeInfo, scope, ctx, options, state);
            if (!result.IsPaused)
            {
                state.Park();
                instruction.idleState = state;
            }
            else
            {
                state.DetachBodyScope();
            }
            return result;
        }

        private static NeoScriptExecutionResult RunFor(
            NeoClient client,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options,
            ForExecutionState state)
        {
            try
            {
                NeoScriptExecutionResult result;
                // The handler lives here so the loop's frame has no exception
                // region and keeps its locals in registers. The state's phase
                // is the one the loop was in when the expression suspended.
                try
                {
                    result = RunForCore(
                        client,
                        returnTypeInfo,
                        scope,
                        ctx,
                        options,
                        state);
                }
                catch (NeoFunctionCallSuspended suspended) when (state.Phase != ForPhase.Body)
                {
                    result = PauseFor(client, returnTypeInfo, scope, ctx, options, state, suspended);
                }
                return result.IsPaused
                    ? RestoreBindingOnFailure(result, state, scope)
                    : result;
            }
            catch
            {
                state.RestoreBinding(scope);
                throw;
            }
        }

        private static void ValidateRangeLoop(ForInstruction instruction, NeoScriptScope scope)
        {
            if (instruction.rangeEndId is null)
                return;
            scope.TryGetValue(instruction.initializer.id, out object? start);
            scope.TryGetValue(instruction.rangeEndId, out object? end);
            NSGetterEvaluator.RangeBound(start, "start");
            NSGetterEvaluator.RangeBound(end, "end");
        }

        /// <summary>
        /// Runs the loop from the state's phase, which is the first one for
        /// a new run and the one a paused run stopped in for a resumed one.
        /// </summary>
        private static NeoScriptExecutionResult RunForCore(
            NeoClient client,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options,
            ForExecutionState state)
        {
            ForInstruction instruction = state.Instruction;
            NSGetterEvaluator.Context? immediateContext = state.ImmediateContext;
            Instruction[] body = instruction.instructions;
            // The usual iterator: an assignment to a local.
            var assignment = instruction.iterator as AssignInstruction;
            VariablePointer? iteratorLocal = assignment is { bindings: null }
                ? assignment.target.pointer as VariablePointer
                : null;
            NeoScriptScope? bodyScope = null;
            // Each change of phase moves the state to it too, which RunFor's
            // handler reads when an expression suspends.
            ForPhase phase = state.Phase;
            if (phase == ForPhase.Initializer)
            {
                scope[instruction.initializer.id] = Eval(
                    instruction.initializer.pointer,
                    scope,
                    immediateContext ?? DeferredLoopContext(client, ctx, state.ExpressionState, options));
                ValidateRangeLoop(instruction, scope);
                phase = ForPhase.Condition;
                state.MoveTo(phase);
            }
            while (true)
            {
                if (phase == ForPhase.Condition)
                {
                    bool shouldEnter = EvaluateBoolean(
                        instruction.condition,
                        scope,
                        immediateContext ?? DeferredLoopContext(client, ctx, state.ExpressionState, options));
                    if (!shouldEnter)
                    {
                        state.RestoreBinding(scope);
                        return default;
                    }
                    phase = ForPhase.Body;
                    state.MoveTo(phase);
                }
                if (phase == ForPhase.Body)
                {
                    bodyScope ??= state.EnsureBodyScope(scope, body, ref instruction.bodyLayout);
                    NeoScriptExecutionResult bodyResult = ExecuteBlock(
                        client, body, returnTypeInfo, bodyScope, ctx, options, immediateContext);
                    if (bodyResult.IsPaused)
                    {
                        return ResumeForWhenCompleted(
                            client, returnTypeInfo, scope, ctx, options, state, bodyResult, afterIterator: false);
                    }
                    state.ResetBodyScope();
                    if (EndsForBody(scope, state, bodyResult))
                        return LoopTerminal(bodyResult);
                    phase = ForPhase.Iterator;
                }
                NSGetterEvaluator.Context iteratorContext =
                    immediateContext ?? DeferredLoopContext(client, ctx, state.ExpressionState, options);
                if (iteratorLocal is not null)
                {
                    // The usual counter steps in place, as AssignLocal's
                    // first lane would, without its frame.
                    if (assignment!.step <= 0
                        || NSGetterEvaluator.HasActiveSort(iteratorContext)
                        || !scope.TryStepOwnNumber(iteratorLocal, assignment.stepBy))
                    {
                        AssignLocal(assignment, iteratorLocal, scope, iteratorContext);
                    }
                }
                else if (assignment is not null)
                {
                    NeoScriptExecutionResult nestedSetter = ExecuteAssign(client, assignment, scope, iteratorContext, options);
                    if (nestedSetter.IsPaused)
                    {
                        return ResumeForWhenCompleted(
                            client, returnTypeInfo, scope, ctx, options, state, nestedSetter, afterIterator: true);
                    }
                }
                else
                {
                    Eval(((FunctionCallInstruction)instruction.iterator).call, scope, iteratorContext);
                }
                phase = ForPhase.Condition;
                state.MoveTo(phase);
            }
        }

        /// <summary>
        /// A deferred frame's context for the loop expression it is about
        /// to evaluate, which starts a new attempt. An immediate frame's
        /// state counts nothing, so it has no attempt to start.
        /// </summary>
        private static NSGetterEvaluator.Context DeferredLoopContext(
            NeoClient client,
            NSGetterEvaluator.Context ctx,
            ExpressionResumeState expressionState,
            NeoScriptExecutionOptions? options)
        {
            expressionState.BeginInstructionAttempt();
            return ExpressionContextFor(client, ctx, expressionState, options);
        }

        // The pause paths below live outside RunForCore so its hot frame
        // captures nothing: a lambda there allocates its closure on every
        // call, paused or not.
        private static NeoScriptExecutionResult PauseFor(
            NeoClient client,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options,
            ForExecutionState state,
            NeoFunctionCallSuspended suspended) =>
            PauseLoopExpression(
                suspended,
                state.ExpressionState,
                options,
                () => RunFor(client, returnTypeInfo, scope, ctx, options, state));

        private static NeoScriptExecutionResult ResumeForWhenCompleted(
            NeoClient client,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options,
            ForExecutionState state,
            NeoScriptExecutionResult result,
            bool afterIterator) =>
            ThenWhenCompleted(result, settled =>
            {
                if (!afterIterator)
                    return ResumeForAfterBody(client, returnTypeInfo, scope, ctx, options, state, settled);
                state.MoveTo(ForPhase.Condition);
                return RunFor(client, returnTypeInfo, scope, ctx, options, state);
            });

        private static NeoScriptExecutionResult RestoreBindingOnFailure(
            NeoScriptExecutionResult result,
            LoopExecutionState state,
            NeoScriptScope scope) =>
            result.ObserveFailure(_ => state.RestoreBinding(scope));

        private static NeoScriptExecutionResult ResumeForAfterBody(
            NeoClient client,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options,
            ForExecutionState state,
            NeoScriptExecutionResult bodyResult)
        {
            state.ResetBodyScope();
            return EndsForBody(scope, state, bodyResult)
                ? LoopTerminal(bodyResult)
                : RunFor(
                client,
                returnTypeInfo,
                scope,
                ctx,
                options,
                state);
        }

        // Whether a body's transfer ends the loop; if not, the loop moves on.
        // A bool, not a nullable result: that is wider than two registers, so
        // Mono copies it out through a write-barriered range copy.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool EndsForBody(
            NeoScriptScope scope,
            ForExecutionState state,
            NeoScriptExecutionResult bodyResult)
        {
            if (bodyResult.EndsLoop)
            {
                state.RestoreBinding(scope);
                return true;
            }
            state.MoveTo(ForPhase.Iterator);
            return false;
        }

        /// <summary>The result of a loop its body's transfer ended: a break falls through.</summary>
        private static NeoScriptExecutionResult LoopTerminal(NeoScriptExecutionResult bodyResult) =>
            bodyResult.IsBreak
                ? NeoScriptExecutionResult.Completed(
                    returned: false,
                    returnValue: null)
                : bodyResult;

        private static NeoScriptExecutionResult ExecuteForEach(
            NeoClient client,
            ForEachInstruction instruction,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options,
            NSGetterEvaluator.Context? immediateContext)
        {
            ValidateForEachInstructionMetadata(instruction);
            // Reused as ExecuteFor reuses its state, but only by the client
            // that parked it: its snapshot keeps that client and its rows.
            var state = ReferenceEquals(instruction.idleStateClient, client)
                ? instruction.idleState as ForEachExecutionState
                : null;
            if (state is null)
            {
                state = new ForEachExecutionState(instruction, scope, options);
            }
            else
            {
                // Claimed, so a recursive run of this loop builds its own.
                instruction.idleState = null;
                state.Begin(scope, options);
            }
            state.ImmediateContext = immediateContext;
            try
            {
                NeoScriptExecutionResult result = RunForEach(client, returnTypeInfo, scope, ctx, options, state);
                if (result.IsPaused)
                {
                    state.DetachBodyScope();
                    return FinishDeferredForEach(result, state, scope, ctx);
                }
                CloseForEach(state, scope, ctx, true);
                state.Park();
                instruction.idleState = state;
                if (!ReferenceEquals(instruction.idleStateClient, client))
                {
                    instruction.idleStateClient = client;
                    client.RememberSchemaResolutionSite(instruction);
                }
                return result;
            }
            catch (Exception error)
            {
                CloseForEach(state, scope, ctx, NeoScriptErrorClassification.IsAuthoredCatchable(error));
                state.Park();
                throw;
            }
        }

        private static NeoScriptExecutionResult FinishDeferredForEach(NeoScriptExecutionResult result,
            ForEachExecutionState state, NeoScriptScope scope, NSGetterEvaluator.Context ctx) =>
            ThenWhenCompleted(result, completed =>
            {
                CloseForEach(state, scope, ctx, true);
                state.Park();
                return completed;
            }).ObserveFailure(error =>
            {
                CloseForEach(state, scope, ctx, NeoScriptErrorClassification.IsAuthoredCatchable(error));
                state.Park();
            });

        private static void CloseForEach(ForEachExecutionState state, NeoScriptScope scope, NSGetterEvaluator.Context ctx, bool cleanup)
        {
            try
            {
                if (state.CursorAcquired)
                {
                    state.CursorAcquired = false;
                    if (cleanup)
                        NSGetterEvaluator.DisposeSequenceCursor(state.Cursor, ctx);
                    else if (state.Cursor is NSGetterEvaluator.ScriptCursor cursor)
                        cursor.Abandon();
                }
            }
            finally
            {
                state.Cursor = null;
                state.RestoreBinding(scope);
            }
        }

        private static NeoScriptExecutionResult RunForEach(
            NeoClient client,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options,
            ForEachExecutionState state)
        {
            try
            {
                NeoScriptExecutionResult result = RunForEachCore(
                    client,
                    returnTypeInfo,
                    scope,
                    ctx,
                    options,
                    state);
                return result.IsPaused
                    ? RestoreBindingOnFailure(result, state, scope)
                    : result;
            }
            catch
            {
                state.RestoreBinding(scope);
                throw;
            }
        }

        private static NeoScriptExecutionResult RunForEachCore(
            NeoClient client,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options,
            ForEachExecutionState state)
        {
            // The body scope lasts the run, as RunWhileCore's does.
            NeoScriptScope? bodyScope = null;
            while (true)
            {
                if (state.Snapshot.Count < 0 && !state.CursorAcquired)
                {
                    NSGetterEvaluator.Context expressionContext =
                        state.ImmediateContext
                        ?? ExpressionContextFor(
                            client,
                            ctx,
                            state.ExpressionState,
                            options);
                    state.ExpressionState.BeginInstructionAttempt();
                    object? collection;
                    try
                    {
                        collection = state.Instruction.collectionPointer is CallGetterPointer getter
                            && state.Instruction.collectionTypeInfo is not (InterfaceTypeInfo or ClassTypeInfo)
                            ? NSGetterEvaluator.EvaluateLoopGetter(getter, scope, expressionContext, state.Snapshot)
                            : Eval(state.Instruction.collectionPointer, scope, expressionContext);
                    }
                    catch (NeoFunctionCallSuspended suspended)
                    {
                        return PauseForEach(
                            client,
                            returnTypeInfo,
                            scope,
                            ctx,
                            options,
                            state,
                            suspended);
                    }
                    if (state.Instruction.collectionTypeInfo is InterfaceTypeInfo or ClassTypeInfo)
                    {
                        state.Cursor = NSGetterEvaluator.AcquireSequenceCursor(collection, state.Instruction.binding.typeInfo, ctx);
                        NSGetterEvaluator.ConsumeImmediately(state.Cursor, state.Instruction, scope, ctx,
                            scoped: collection is NSGetterEvaluator.ScriptSequence && options?.AllowDeferredFunctionCalls != true);
                        state.CursorAcquired = true;
                    }
                    else
                    {
                        // A keyed, non-unique index read produces a fresh array of
                        // ids. The loop alone sees it, even when the body writes
                        // to the source list or calls another script.
                        bool privateSnapshot = state.Instruction.collectionPointer is FunctionPointer
                        {
                            function: ListIndexFunction { info: { unique: false, keyPointer: not null } },
                        };
                        state.Snapshot.Begin(collection, ctx, privateSnapshot);
                    }
                }

                if (state.CursorAcquired ? !NSGetterEvaluator.AdvanceSequenceCursor(state.Cursor, ctx) : !state.Snapshot.MoveNext(ref state.Index))
                {
                    state.RestoreBinding(scope);
                    return NeoScriptExecutionResult.Completed(
                        returned: false,
                        returnValue: null);
                }

                BindForEachEntry(
                    scope,
                    state.Instruction.binding,
                    state.CursorAcquired ? NSGetterEvaluator.ReadSequenceCurrent(state.Cursor, ctx) : state.Snapshot.Resolve(state.Index, ctx),
                    ctx);
                bodyScope ??= state.EnsureBodyScope(
                    scope,
                    state.Instruction.instructions,
                    ref state.Instruction.bodyLayout);
                var body = state.Instruction.instructions;
                if (state.ImmediateContext is { } immediate && body.Length == 1
                    && body[0] is IfInstruction { branches.Length: 1, elseInstructions: null } guard
                    && options is { AllowDeferredFunctionCalls: false })
                {
                    var branch = guard.branches[0];
                    body = EvaluateBoolean(branch.expression, bodyScope, immediate) ? branch.instructions : Array.Empty<Instruction>();
                }
                NeoScriptExecutionResult bodyResult = ExecuteBlock(
                    client,
                    body,
                    returnTypeInfo,
                    bodyScope,
                    ctx,
                    options,
                    state.ImmediateContext);
                if (bodyResult.IsPaused)
                {
                    return ResumeForEachWhenCompleted(
                        client,
                        returnTypeInfo,
                        scope,
                        ctx,
                        options,
                        state,
                        bodyResult);
                }
                state.ResetBodyScope();
                if (EndsForEachBody(scope, state, bodyResult))
                    return LoopTerminal(bodyResult);
            }
        }

        // Outside RunForEachCore for the same reason as PauseFor.
        private static NeoScriptExecutionResult PauseForEach(
            NeoClient client,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options,
            ForEachExecutionState state,
            NeoFunctionCallSuspended suspended) =>
            PauseLoopExpression(
                suspended,
                state.ExpressionState,
                options,
                () => RunForEach(client, returnTypeInfo, scope, ctx, options, state));

        private static NeoScriptExecutionResult ResumeForEachWhenCompleted(
            NeoClient client,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options,
            ForEachExecutionState state,
            NeoScriptExecutionResult bodyResult) =>
            ThenWhenCompleted(
                bodyResult,
                afterBody => ResumeForEachAfterBody(client, returnTypeInfo, scope, ctx, options, state, afterBody));

        private static NeoScriptExecutionResult ResumeForEachAfterBody(
            NeoClient client,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options,
            ForEachExecutionState state,
            NeoScriptExecutionResult bodyResult)
        {
            state.ResetBodyScope();
            return EndsForEachBody(scope, state, bodyResult)
                ? LoopTerminal(bodyResult)
                : RunForEach(
                client,
                returnTypeInfo,
                scope,
                ctx,
                options,
                state);
        }

        // As EndsForBody.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool EndsForEachBody(
            NeoScriptScope scope,
            ForEachExecutionState state,
            NeoScriptExecutionResult bodyResult)
        {
            if (bodyResult.EndsLoop)
            {
                state.RestoreBinding(scope);
                return true;
            }
            state.Index++;
            return false;
        }

        /// <summary>
        /// Binds a foreach variable to its next entry. An Int or Float
        /// binding of a double entry is a number slot, as a for counter is:
        /// coercion leaves an Int as it is and rounds a Float through float,
        /// and a number slot reads back as the same boxed double.
        /// </summary>
        private static void BindForEachEntry(
            NeoScriptScope scope,
            LoopBinding binding,
            object? entry,
            NSGetterEvaluator.Context ctx)
        {
            if (entry is double number)
            {
                MemberKind kind = binding.typeInfo.type;
                if (kind == MemberKind.Int)
                {
                    scope.SetLocalNumber(binding, number, ctx.bareNumber);
                    return;
                }
                if (kind == MemberKind.Float)
                {
                    scope.SetLocalNumber(binding, (double)(float)number, ctx.bareNumber);
                    return;
                }
            }
            scope.SetLocal(binding, CoerceSetterValue(entry, binding.typeInfo, ctx));
        }

        private static void ValidateForInstructionMetadata(
            ForInstruction? instruction)
        {
            if (instruction?.initializer is null
                || string.IsNullOrEmpty(instruction.initializer.id)
                || instruction.initializer.typeInfo is null
                || instruction.initializer.pointer is null
                || instruction.condition?.condition is null
                || !ValidForIterator(instruction.iterator)
                || instruction.instructions is null)
            {
                throw new NeoScriptPreExecutionValidationError(
                    "NeoScript for loop contains malformed metadata; its compiled IR is stale or corrupt.");
            }
        }

        private static bool ValidForIterator(Instruction? iterator) => iterator switch
        {
            AssignInstruction assign => assign.target?.pointer is not null
                && assign.target.typeInfo is not null
                && !string.IsNullOrEmpty(assign.operatorValue)
                && assign.pointer is not null,
            FunctionCallInstruction call => call.call is not null,
            _ => false,
        };

        private static void ValidateForEachInstructionMetadata(
            ForEachInstruction? instruction)
        {
            bool validCollectionType = instruction?.collectionTypeInfo switch
            {
                CollectionTypeInfo collection =>
                    collection.required
                    && collection.entryTypeInfo is not null
                    && (collection.type == MemberKind.List
                        || collection.type == MemberKind.Set
                        || collection.type == MemberKind.Dictionary),
                InterfaceTypeInfo iterable => iterable.required,
                ClassTypeInfo iterable => iterable.required,
                LookupTypeInfo lookup =>
                    lookup.required
                    && lookup.entryTypeInfo is not null
                    && lookup.type == MemberKind.Lookup,
                _ => false,
            };
            if (instruction?.binding is null
                || string.IsNullOrEmpty(instruction.binding.id)
                || instruction.binding.typeInfo is null
                || !instruction.binding.isReadonly
                || instruction.collectionPointer is null
                || !validCollectionType
                || instruction.instructions is null)
            {
                throw new NeoScriptPreExecutionValidationError(
                    "NeoScript foreach loop contains malformed metadata; its compiled IR is stale or corrupt.");
            }
        }

        /// <summary>
        /// Validates a switch once and returns its normalized case labels per
        /// section. Instructions are immutable after load, so the labels are
        /// cached on the instruction.
        /// </summary>
        private static SwitchLabelIndex ValidateSwitchInstructionMetadata(
            SwitchInstruction? instruction)
        {
            if (instruction?.sectionByLabel is { } cached)
                return cached;
            if (instruction?.selector is null
                || instruction.sections is null)
            {
                throw new NeoScriptPreExecutionValidationError(
                    "NeoScript switch is missing its selector or sections; its compiled IR is stale or corrupt.");
            }
            ValidateSwitchSelectorType(instruction.selectorTypeInfo);
            var sectionByLabel = new Dictionary<object, int>();
            for (int i = 0; i < instruction.sections.Length; i++)
            {
                SwitchSection? section = instruction.sections[i];
                if (section?.labels is null
                    || section.labels.Length == 0
                    || section.instructions is null)
                {
                    throw new NeoScriptPreExecutionValidationError(
                        "NeoScript switch contains a malformed case section; its compiled IR is stale or corrupt.");
                }
                for (int j = 0; j < section.labels.Length; j++)
                {
                    object label = NormalizeSwitchLabel(
                        section.labels[j],
                        instruction.selectorTypeInfo);
                    if (sectionByLabel.ContainsKey(label))
                    {
                        throw new NeoScriptPreExecutionValidationError(
                            "NeoScript switch contains a duplicate normalized case label; its compiled IR is stale or corrupt.");
                    }
                    sectionByLabel.Add(label, i);
                }
            }
            return instruction.sectionByLabel = new SwitchLabelIndex(sectionByLabel);
        }

        private static void ValidateTryInstructionMetadata(
            TryInstruction? instruction)
        {
            if (instruction?.instructions is null
                || instruction.catches is null
                || (instruction.catches.Length == 0 && instruction.finallyInstructions is null))
            {
                throw new NeoScriptPreExecutionValidationError(
                    "NeoScript try/catch is missing its body or catch clauses; its compiled IR is stale or corrupt.");
            }
            var bindingIds = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < instruction.catches.Length; i++)
            {
                CatchClause? clause = instruction.catches[i];
                if (clause?.binding is null
                    || string.IsNullOrEmpty(clause.binding.id)
                    || !bindingIds.Add(clause.binding.id)
                    || !clause.binding.isReadonly
                    || clause.binding.typeInfo is null
                    || clause.binding.typeInfo.type is not (MemberKind.String or MemberKind.Class or MemberKind.Generic)
                    || !clause.binding.typeInfo.required
                    || clause.instructions is null
                    || (clause.filter is null
                        && clause.binding.typeInfo.type == MemberKind.String
                        && i != instruction.catches.Length - 1))
                {
                    throw new NeoScriptPreExecutionValidationError(
                        "NeoScript try/catch contains malformed or unordered catch metadata; its compiled IR is stale or corrupt.");
                }
            }
        }

        private static NeoScriptExecutionResult ExecuteSwitch(
            NeoClient client,
            SwitchInstruction instruction,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options)
        {
            if (instruction is null)
            {
                throw new NeoScriptPreExecutionValidationError(
                    "NeoScript switch instruction is missing; its compiled IR is stale or corrupt.");
            }
            SwitchLabelIndex sectionByLabel = ValidateSwitchInstructionMetadata(instruction);
            if (options?.AllowDeferredFunctionCalls == true)
            {
                return RunDeferredSwitch(
                    client,
                    instruction,
                    sectionByLabel,
                    ExpressionResumeState.ForInstruction(instruction, options),
                    returnTypeInfo,
                    scope,
                    ctx,
                    options);
            }
            // An immediate frame cannot suspend, so its selector needs no
            // resume state.
            object? selectorValue = Eval(
                instruction.selector,
                scope,
                ExpressionContextFor(
                    client,
                    ctx,
                    ExpressionResumeState.Immediate,
                    options));
            return RunSwitchSection(
                client,
                SelectSwitchInstructions(instruction, sectionByLabel, selectorValue),
                returnTypeInfo,
                scope,
                ctx,
                options);
        }

        private static NeoScriptExecutionResult RunDeferredSwitch(
            NeoClient client,
            SwitchInstruction instruction,
            SwitchLabelIndex sectionByLabel,
            ExpressionResumeState expressionState,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions options)
        {
            expressionState.BeginInstructionAttempt();
            object? selectorValue;
            try
            {
                selectorValue = Eval(
                    instruction.selector,
                    scope,
                    ExpressionContextFor(
                        client,
                        ctx,
                        expressionState,
                        options));
            }
            catch (NeoFunctionCallSuspended suspended)
            {
                // The resumed attempt replays the selector from the recorded
                // results of its completed calls.
                return PauseLoopExpression(
                    suspended,
                    expressionState,
                    options,
                    () => RunDeferredSwitch(
                        client,
                        instruction,
                        sectionByLabel,
                        expressionState,
                        returnTypeInfo,
                        scope,
                        ctx,
                        options));
            }
            return RunSwitchSection(
                client,
                SelectSwitchInstructions(instruction, sectionByLabel, selectorValue),
                returnTypeInfo,
                scope,
                ctx,
                options);
        }

        private static NeoScriptExecutionResult RunSwitchSection(
            NeoClient client,
            Instruction[]? selectedInstructions,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options)
        {
            if (selectedInstructions is null)
            {
                return NeoScriptExecutionResult.Completed(
                    returned: false,
                    returnValue: null);
            }

            NeoScriptExecutionResult bodyResult = ExecuteInstructions(
                client,
                selectedInstructions,
                returnTypeInfo,
                BlockScopeFor(selectedInstructions, scope),
                ctx,
                0,
                null,
                options);
            if (bodyResult.IsPaused)
                return ThenWhenCompleted(bodyResult, ApplySwitchBodyTransfer);
            return ApplySwitchBodyTransfer(bodyResult);
        }

        /// <summary>
        /// The scope a block runs in: its own child when it declares locals,
        /// which must not escape it, and otherwise the enclosing scope.
        /// </summary>
        private static NeoScriptScope BlockScopeFor(
            Instruction[] instructions,
            NeoScriptScope scope) =>
            NeoScriptScopeLayout.DeclaresLocals(instructions) ? scope.CreateBlock() : scope;

        private static NeoScriptExecutionResult ApplySwitchBodyTransfer(
            NeoScriptExecutionResult bodyResult)
        {
            if (bodyResult.IsBreak)
            {
                return NeoScriptExecutionResult.Completed(
                    returned: false,
                    returnValue: null);
            }
            if (bodyResult.IsFallthrough)
            {
                throw new NeoScriptPreExecutionValidationError(
                    "Corrupt NeoScript switch IR: selected section reached its end.");
            }
            return bodyResult;
        }

        private static bool IsAuthoredCatchableError(Exception exception) =>
            NeoScriptErrorClassification.IsAuthoredCatchable(exception);

        // One section map covers one selector type, so a case key needs no
        // type tag: numbers, bools, strings and enum option ids key directly.
        private static readonly object NullSwitchLabel = new();

        private static object SwitchSelectorKey(
            TypeInfo selectorTypeInfo,
            object? value)
        {
            if (value is null)
            {
                if (selectorTypeInfo.required)
                {
                    throw new NSGetterRuntimeError(
                        "NeoScript switch selector evaluated to null for a required selector type; its compiled IR is stale or corrupt.");
                }
                return NullSwitchLabel;
            }

            switch (selectorTypeInfo.type)
            {
                case MemberKind.Int:
                    if (!TryNormalizeSwitchInteger(value, out double number))
                    {
                        throw SwitchValueTypeError("selector", selectorTypeInfo);
                    }
                    return NSGetterEvaluator.Box(number);
                case MemberKind.String:
                    if (value is not string text)
                    {
                        throw SwitchValueTypeError("selector", selectorTypeInfo);
                    }
                    return text;
                case MemberKind.Bool:
                    if (value is not bool boolean)
                    {
                        throw SwitchValueTypeError("selector", selectorTypeInfo);
                    }
                    return NSGetterEvaluator.Box(boolean);
                case MemberKind.Enum:
                    if (value is not object?[] options
                        || options.Length != 1
                        || options[0] is not string optionId
                        || string.IsNullOrEmpty(optionId))
                    {
                        throw SwitchValueTypeError("selector", selectorTypeInfo);
                    }
                    return optionId;
                default:
                    throw SwitchValueTypeError("selector", selectorTypeInfo);
            }
        }

        /// <summary>The instructions a selector value runs, or null when no section and no default match.</summary>
        private static Instruction[]? SelectSwitchInstructions(
            SwitchInstruction instruction,
            SwitchLabelIndex sectionByLabel,
            object? value) =>
            sectionByLabel.TryGetSection(SwitchSelectorKey(instruction.selectorTypeInfo, value), out int section)
                ? instruction.sections[section].instructions
                : instruction.defaultInstructions;

        /// <summary>
        /// A switch's normalized case labels and their sections. Most switches
        /// have a few labels, which a scan compares faster than a dictionary
        /// hashes the selector.
        /// </summary>
        internal sealed class SwitchLabelIndex
        {
            private const int ScannedLabels = 8;
            private readonly object[]? labels;
            private readonly int[]? sections;
            private readonly Dictionary<object, int>? wide;

            internal SwitchLabelIndex(Dictionary<object, int> sectionByLabel)
            {
                if (sectionByLabel.Count > ScannedLabels)
                {
                    wide = sectionByLabel;
                    return;
                }
                labels = new object[sectionByLabel.Count];
                sections = new int[sectionByLabel.Count];
                int index = 0;
                foreach (var pair in sectionByLabel)
                {
                    labels[index] = pair.Key;
                    sections[index] = pair.Value;
                    index++;
                }
            }

            internal bool TryGetSection(object key, out int section)
            {
                if (wide is not null)
                    return wide.TryGetValue(key, out section);
                for (int i = 0; i < labels!.Length; i++)
                {
                    if (labels[i].Equals(key))
                    {
                        section = sections![i];
                        return true;
                    }
                }
                section = -1;
                return false;
            }
        }

        private static object NormalizeSwitchLabel(
            Value label,
            TypeInfo selectorTypeInfo)
        {
            if (label?.typeInfo is null)
            {
                throw new NeoScriptPreExecutionValidationError(
                    "NeoScript switch case label is missing type information; its compiled IR is stale or corrupt.");
            }
            TypeInfo labelTypeInfo = label.typeInfo;
            if (labelTypeInfo.type == MemberKind.Null)
            {
                if (!labelTypeInfo.required
                    || label.value?.Type != Newtonsoft.Json.Linq.JTokenType.Null
                    || selectorTypeInfo.required)
                {
                    throw SwitchMetadataTypeError(selectorTypeInfo);
                }
                return NullSwitchLabel;
            }

            if (!labelTypeInfo.required
                || labelTypeInfo.type != selectorTypeInfo.type
                || selectorTypeInfo.type == MemberKind.Enum
                    && (labelTypeInfo is not EnumTypeInfo labelEnum
                        || selectorTypeInfo is not EnumTypeInfo selectorEnum
                        || !string.Equals(
                            labelEnum.enumId,
                            selectorEnum.enumId,
                            StringComparison.Ordinal)))
            {
                throw SwitchMetadataTypeError(selectorTypeInfo);
            }

            Newtonsoft.Json.Linq.JToken? token = label.value;
            switch (selectorTypeInfo.type)
            {
                case MemberKind.Int:
                    if ((token?.Type != Newtonsoft.Json.Linq.JTokenType.Integer
                            && token?.Type != Newtonsoft.Json.Linq.JTokenType.Float)
                        || !TryNormalizeSwitchInteger(
                            token.ToObject<double>(),
                            out double integer))
                    {
                        throw SwitchMetadataTypeError(selectorTypeInfo);
                    }
                    return integer;
                case MemberKind.String:
                    if (token?.Type != Newtonsoft.Json.Linq.JTokenType.String)
                    {
                        throw SwitchMetadataTypeError(selectorTypeInfo);
                    }
                    return token.ToObject<string>()!;
                case MemberKind.Bool:
                    if (token?.Type != Newtonsoft.Json.Linq.JTokenType.Boolean)
                    {
                        throw SwitchMetadataTypeError(selectorTypeInfo);
                    }
                    return token.ToObject<bool>();
                case MemberKind.Enum:
                    if (token is not Newtonsoft.Json.Linq.JArray enumOptions
                        || enumOptions.Count != 1
                        || enumOptions[0]?.Type
                            != Newtonsoft.Json.Linq.JTokenType.String
                        || string.IsNullOrEmpty(enumOptions[0]!.ToObject<string>()))
                    {
                        throw SwitchMetadataTypeError(selectorTypeInfo);
                    }
                    return enumOptions[0]!.ToObject<string>()!;
                default:
                    throw SwitchMetadataTypeError(selectorTypeInfo);
            }
        }

        private static void ValidateSwitchSelectorType(TypeInfo? selectorTypeInfo)
        {
            if (selectorTypeInfo is null
                || selectorTypeInfo.type != MemberKind.Int
                    && selectorTypeInfo.type != MemberKind.String
                    && selectorTypeInfo.type != MemberKind.Bool
                    && selectorTypeInfo.type != MemberKind.Enum
                || selectorTypeInfo.type == MemberKind.Enum
                    && (selectorTypeInfo is not EnumTypeInfo enumType
                        || string.IsNullOrEmpty(enumType.enumId)))
            {
                throw new NeoScriptPreExecutionValidationError(
                    "NeoScript switch selector type must be int, string, bool, or enum; its compiled IR is stale or corrupt.");
            }
        }

        private static bool TryNormalizeSwitchInteger(
            object value,
            out double number)
        {
            switch (value)
            {
                case int integer:
                    number = integer;
                    break;
                case long integer:
                    number = integer;
                    break;
                case short integer:
                    number = integer;
                    break;
                case double floating:
                    number = floating;
                    break;
                case float floating:
                    number = floating;
                    break;
                default:
                    number = 0d;
                    return false;
            }
            if (double.IsNaN(number)
                || double.IsInfinity(number)
                || !NeoNumbers.IsWhole(number)
                || Math.Abs(number) > 9007199254740991d)
            {
                return false;
            }
            // -0 and 0 are one case.
            if (number == 0d)
                number = 0d;
            return true;
        }

        private static NSGetterRuntimeError SwitchValueTypeError(
            string subject,
            TypeInfo selectorTypeInfo) => new(
                $"NeoScript switch {subject} is inconsistent with declared " +
                $"{selectorTypeInfo.type} selector type; its compiled IR is stale or corrupt.");

        private static NeoScriptPreExecutionValidationError SwitchMetadataTypeError(
            TypeInfo selectorTypeInfo) => new(
                "NeoScript switch case label is inconsistent with declared " +
                $"{selectorTypeInfo.type} selector type; its compiled IR is stale or corrupt.");

        /// <summary>
        /// Expression context for a statement-level expression (loop phases,
        /// switch selectors, catch filters). Immediate frames reuse the
        /// context their block already carries; only recording frames need a
        /// fresh context per attempt.
        /// </summary>
        private static NSGetterEvaluator.Context ExpressionContextFor(
            NeoClient client,
            NSGetterEvaluator.Context ctx,
            ExpressionResumeState expressionState,
            NeoScriptExecutionOptions? options)
        {
            if (options?.AllowDeferredFunctionCalls == true)
            {
                // A deferred frame gives the shared state only to an
                // instruction that cannot call: it never uses the handlers.
                if (ReferenceEquals(expressionState, ExpressionResumeState.Immediate))
                    return ctx;
            }
            else
            {
                if (options is not null
                    && options.immediateHandlers is not null
                    && ReferenceEquals(ctx.expressionHandlers, options.immediateHandlers))
                {
                    return ctx;
                }
                if (ReferenceEquals(ctx.immediateExpressionSource, ctx)
                    && ReferenceEquals(ctx.immediateExpressionOptions, options)
                    && ctx.immediateExpressionContext is { } cached
                    && ReferenceEquals(cached.client, client))
                {
                    return cached;
                }
                if (ReferenceEquals(expressionState, ExpressionResumeState.Immediate))
                {
                    // Cached as an immediate frame caches its own.
                    NSGetterEvaluator.Context built = BuildExpressionContext(client, ctx, expressionState, options);
                    ctx.immediateExpressionSource = ctx;
                    ctx.immediateExpressionContext = built;
                    ctx.immediateExpressionState = expressionState;
                    ctx.immediateExpressionOptions = options;
                    return built;
                }
            }
            return BuildExpressionContext(client, ctx, expressionState, options);
        }

        // The handlers are immutable and ExitFunction restores the caller's, so
        // installing them on the function's context here avoids cloning it
        // again when its first instruction executes. frame is the in-place
        // frame the body runs in, or -1 on a context of its own.
        internal static void PrepareFunctionContext(
            NSGetterEvaluator.Context ctx, NeoScriptExecutionOptions options, int frame)
        {
            if (options.AllowDeferredFunctionCalls)
                return;
            EnsureImmediateHandlers(ctx.client, options);
            ctx.BindFrameHandlers(frame, options.immediateHandlers!);
        }

        private static void EnsureImmediateHandlers(NeoClient client, NeoScriptExecutionOptions options)
        {
            if (options.immediateHandlers is not null)
                return;
            InitializeImmediateHandlers(client, options);
        }

        private static void InitializeImmediateHandlers(NeoClient client, NeoScriptExecutionOptions options)
        {
            options.immediateHandlers = new ImmediateHandlers(client, options);
        }

        private static NSGetterEvaluator.Context BuildExpressionContext(
            NeoClient client,
            NSGetterEvaluator.Context ctx,
            ExpressionResumeState expressionState,
            NeoScriptExecutionOptions? options)
        {
            // Immediate frames cannot resume. Retaining every nested call's
            // result and dynamic occurrence key only adds allocations there.
            if (options?.AllowDeferredFunctionCalls != true)
                expressionState.DisableRecording();
            if (options is not null
                && ReferenceEquals(expressionState, ExpressionResumeState.Immediate)
                && ReferenceEquals(options.Client, client))
            {
                // The immediate resume state is stateless, so the handlers
                // depend only on (client, options): build them once and let
                // every nested frame inherit them through the context fork.
                EnsureImmediateHandlers(client, options);
                return ctx.WithExpressionHandlers(options.immediateHandlers!);
            }
            return ctx.WithExpressionHandlers(new FrameHandlers(client, expressionState, options));
        }

        /// <summary>
        /// The handlers every immediate frame of one (client, options) pair
        /// shares: the immediate resume state is stateless.
        /// </summary>
        internal sealed class ImmediateHandlers : NSGetterEvaluator.Context.ExpressionHandlers
        {
            private readonly NeoClient client;
            private readonly NeoScriptExecutionOptions options;

            internal ImmediateHandlers(NeoClient client, NeoScriptExecutionOptions options)
            {
                this.client = client;
                this.options = options;
            }

            internal override object? Call(CallFunctionPointer pointer, NeoScriptScope scope, NSGetterEvaluator.Context ctx)
            {
                if (pointer.resolvedTargets is { function: { CanRunInline: true } function } site
                    && ReferenceEquals(site.schemaResolution, client.SchemaResolution)
                    && !options.AllowDeferredFunctionCalls && ReferenceEquals(options.immediateHandlers, this)
                    && pointer.receiver.staticConstruction == null && pointer.interfaceConstruction == null && pointer.staticConstruction == null
                    && pointer.interfaceMember == null && ctx.staticConstruction == null && ctx.interfaceConstruction == null
                    && ReferenceEquals(client.ActiveScriptContext, ctx) && ctx.allocationTracker.ActiveExecutionCount != 0)
                {
                    if (pointer.receiver.IsStatic && site.receiverClassId == null && function.IsStatic)
                        return NeoNSFunctionRuntime.RunInner(client, function, null, scope, ctx, options, pointer);
                    if (pointer.receiver.IsInstance && pointer.receiver.pointer is VariablePointer v && !client.HoldsScriptAliases
                        && pointer.memberId != NeoSequenceContract.GetEnumerator && scope.TryReadSlotValue(v, out var receiver)
                        && (site.receiverClassId == null && function.IsExtension && receiver is object?[] { Length: 1 } option && option[0] is string
                            && receiver.GetType() == typeof(object[])
                            ? function : NSGetterEvaluator.TryBoundReceiver(receiver, ctx, site)) is { CanRunInline: true } target)
                        return NeoNSFunctionRuntime.RunInner(client, target, receiver, scope, ctx, options, pointer);
                }
                return CallFunction(client, pointer, scope, ctx, options, CallSiteKey(pointer));
            }

            internal override object? Initialize(ObjectInitializerPointer pointer, NeoScriptScope scope, NSGetterEvaluator.Context ctx) =>
                EvalObjectInitializer(pointer, scope, ctx, ExpressionResumeState.Immediate, options);

            internal override object? Increment(IncrementPointer pointer, NeoScriptScope scope, NSGetterEvaluator.Context ctx) =>
                EvalIncrement(pointer, scope, ctx, ExpressionResumeState.Immediate, options);
        }

        /// <summary>The handlers of one frame, recording into its resume state.</summary>
        private sealed class FrameHandlers : NSGetterEvaluator.Context.ExpressionHandlers
        {
            private readonly NeoClient client;
            private readonly ExpressionResumeState expressionState;
            private readonly NeoScriptExecutionOptions? options;

            internal FrameHandlers(
                NeoClient client,
                ExpressionResumeState expressionState,
                NeoScriptExecutionOptions? options)
            {
                this.client = client;
                this.expressionState = expressionState;
                this.options = options;
            }

            internal override object? Call(CallFunctionPointer pointer, NeoScriptScope scope, NSGetterEvaluator.Context ctx) =>
                EvalFunctionCall(client, pointer, scope, ctx, expressionState, options);

            internal override object? Initialize(ObjectInitializerPointer pointer, NeoScriptScope scope, NSGetterEvaluator.Context ctx) =>
                EvalObjectInitializer(pointer, scope, ctx, expressionState, options);

            internal override object? Increment(IncrementPointer pointer, NeoScriptScope scope, NSGetterEvaluator.Context ctx) =>
                EvalIncrement(pointer, scope, ctx, expressionState, options);
        }

        private static NeoScriptExecutionResult PauseLoopExpression(
            NeoFunctionCallSuspended suspended,
            ExpressionResumeState expressionState,
            NeoScriptExecutionOptions? options,
            Func<NeoScriptExecutionResult> resume)
        {
            options?.WarnDeferred(suspended.MemberId);
            return ResumeAfterNestedCall(suspended.Execution);

            NeoScriptExecutionResult ResumeAfterNestedCall(
                NeoScriptExecutionResult nestedResult)
            {
                if (nestedResult.IsPaused)
                {
                    return nestedResult.Then(ResumeAfterNestedCall);
                }
                expressionState.StoreValue(
                    suspended.ResumeKey,
                    nestedResult.ReturnValue);
                return resume();
            }
        }

        private static NeoScriptExecutionResult PauseAtInstruction(
            NeoClient client,
            Instruction[] instructions,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            int instructionIndex,
            ExpressionResumeState expressionState,
            NeoFunctionCallSuspended suspended,
            NeoScriptExecutionOptions? options)
        {
            options?.WarnDeferred(suspended.MemberId);
            return ResumeAfterNestedCall(suspended.Execution);

            NeoScriptExecutionResult ResumeAfterNestedCall(
                NeoScriptExecutionResult nestedResult)
            {
                if (nestedResult.IsPaused)
                {
                    return nestedResult.Then(ResumeAfterNestedCall);
                }
                expressionState.StoreValue(
                    suspended.ResumeKey,
                    nestedResult.ReturnValue);
                return ExecuteInstructions(
                    client,
                    instructions,
                    returnTypeInfo,
                    scope,
                    ctx,
                    instructionIndex,
                    expressionState,
                    options);
            }
        }

        /// <summary>
        /// Continues a frame at <paramref name="nextIndex"/> once a nested
        /// block settles. Lives outside <see cref="ExecuteInstructions"/> so
        /// the frame loop itself captures nothing: a lambda in that method
        /// would allocate its closure on every frame, settled or not.
        /// <paramref name="consumeTerminal"/> continues past a nested
        /// setter's own return; otherwise a non-fallthrough result ends
        /// the frame.
        /// </summary>
        private static NeoScriptExecutionResult ResumeInstructionsAfter(
            NeoClient client,
            Instruction[] instructions,
            TypeInfo returnTypeInfo,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            int nextIndex,
            NeoScriptExecutionOptions? options,
            NeoScriptExecutionResult result,
            bool consumeTerminal)
        {
            return ThenWhenCompleted(result, settled =>
                !consumeTerminal && !settled.IsFallthrough
                    ? settled
                    : ExecuteInstructions(client, instructions, returnTypeInfo, scope, ctx, nextIndex, null, options));
        }

        private static NeoScriptExecutionResult ThenWhenCompleted(
            NeoScriptExecutionResult result,
            Func<NeoScriptExecutionResult, NeoScriptExecutionResult> next)
        {
            if (result.IsPaused)
            {
                return result.Then(resumed => ThenWhenCompleted(resumed, next));
            }
            return next(result);
        }

        // A plain write returns the default fallthrough result, not a
        // nullable one: that is wider than two registers, so Mono copies it
        // out through a write-barriered range copy on every assignment.
        private static NeoScriptExecutionResult ExecuteAssign(
            NeoClient client,
            AssignInstruction instruction,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options)
        {
            if (instruction.bindings is not null)
            {
                foreach (Variable binding in instruction.bindings)
                {
                    if (binding.pointer is VariablePointer variable && scope.ReadObject(variable) is NeoScriptObject { privatePlacement.Grid: not null } attached &&
                        !scope.MaterializesRoot && attached.HasCurrentPlacement(client) &&
                        attached.tracker == ctx.allocationTracker && attached.trackerGeneration == attached.tracker.Generation)
                    {
                        scope.SetEvaluationValue(binding, attached, 0);
                        continue;
                    }
                    double number = 0;
                    object? value = client.PendingScriptWrites is { HasCollections: true } && !scope.MaterializesRoot && IsEntryReceiver(instruction, binding)
                        ? NSGetterEvaluator.EvalEntryReceiver(binding.pointer, scope, ctx)
                        : EvaluateLocal(binding.pointer, binding.id, scope, ctx, out number);
                    CoerceLocalNumeric(ref value, ref number, binding.typeInfo, ctx);
                    value = NSGetterEvaluator.DeclaredRuntimeSet(value, binding.typeInfo, ctx);
                    scope.SetEvaluationValue(binding, value, number);
                }
            }
            if (instruction.target.pointer is VariablePointer variablePointer)
            {
                AssignLocal(instruction, variablePointer, scope, ctx);
                return default;
            }

            object? rhs;
            if (instruction.target.pointer is KeyOfPointer target && instruction.target.typeInfo.type == MemberKind.Vector3
                && ctx.expressionHandlers is null or NeoScriptExecutor.ImmediateHandlers
                && NSGetterEvaluator.TryEvaluateVector3(instruction.pointer, scope, ctx, out var point))
            {
                if (MovePosition(client, instruction.target, target, scope, ctx, point))
                    return default;
                rhs = new NeoVector3Value { x = point.x, y = point.y, z = point.z };
            }
            else
                rhs = Eval(instruction.pointer, scope, ctx);
            if (instruction.target.pointer is GlobalizationMemberPointer globalization)
            {
                NSGetterEvaluator.WriteGlobalizationMember(globalization, rhs, scope, ctx);
                return default;
            }
            if (instruction.target.pointer is CallGetterPointer { interfaceMember: not null } or TypeParameterStaticPointer)
            {
                NSGetterEvaluator.WriteInterfacePointer(instruction.target.pointer, rhs, instruction.target.typeInfo, scope, ctx);
                return default;
            }

            if (instruction.target.writability == WritabilityKind.Setter || instruction.target.pointer is CallGetterPointer)
            {
                ctx.trace.Position(instruction.source);
                return ExecuteSetterAssignment(
                    client,
                    instruction,
                    rhs,
                    scope,
                    ctx,
                    options);
            }
            // Existing storage/local IR carries the operator-applied value in
            // `pointer`; only Setter writability needs to re-read its getter
            // because the property has no storage row of its own.
            // A field write does not itself retain another local alias.
            // Entry targets below capture lists when a local container keeps them.
            object? assigned = CoerceSetterValue(rhs, instruction.target.typeInfo, ctx, captureList: false);
            if (instruction.target.pointer is DerefPointer deref)
                WriteThrough(client, instruction.target, Eval(deref.pointer, scope, ctx), assigned, scope, ctx);
            else
                AssignTarget(client, instruction.target, assigned, scope, ctx, copiesConstructorArgument: true);
            return default;
        }

        /// <summary>Whether <paramref name="binding"/> holds the collection an index assignment writes to.</summary>
        private static bool IsEntryReceiver(AssignInstruction instruction, Variable binding) =>
            instruction.target.pointer is KeyOfPointer { memberId: null, keyOf: { pointer: VariablePointer receiver } }
            && receiver.variableId == binding.id;

        private static bool MovePosition(NeoClient client, WriteTarget writeTarget, KeyOfPointer keyOfPointer,
            NeoScriptScope scope, NSGetterEvaluator.Context ctx, (double x, double y, double z) vector) =>
            keyOfPointer.keyOf.pointer is VariablePointer variableTarget &&
            NSGetterEvaluator.PlacementLocal(scope.ReadObject(variableTarget)) is { privatePlacement.Grid: not null } local &&
            writeTarget.writability is WritabilityKind.Session or WritabilityKind.Local or WritabilityKind.Save or WritabilityKind.Runtime &&
            keyOfPointer.keyOf.key is ValuePointer literal && Eval(literal, scope, ctx) is "Position" &&
            local.tracker == ctx.allocationTracker && local.trackerGeneration == local.tracker.Generation &&
            client.TryMoveRecent(local, vector);

        /// <summary>Writes <paramref name="assigned"/> to a member, static, or entry target.</summary>
        /// <param name="copiesConstructorArgument">
        /// An assignment statement: in a constructor body's own frame, a slot
        /// that owns its collection stores its own copy of a collection
        /// argument (writable-context spec §7).
        /// </param>
        internal static void AssignTarget(
            NeoClient client,
            WriteTarget writeTarget,
            object? assigned,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            bool copiesConstructorArgument = false)
        {
            if (NSGetterEvaluator.HasActiveSort(ctx) && writeTarget.pointer is StaticMemberPointer)
                NSGetterEvaluator.AssertNotSorting(Eval(writeTarget.pointer, scope, ctx), ctx);
            if (writeTarget.pointer is KeyOfPointer keyOfPointer)
            {
                if (assigned is NeoVector3Value vector && MovePosition(client, writeTarget, keyOfPointer, scope, ctx, (vector.x, vector.y, vector.z)))
                    return;
                object? receiver;
                if (client.PendingScriptWrites is { HasCollections: true } && WritesStorage(writeTarget))
                {
                    // An entry of a collection the held batch mutates is
                    // written without reading the collection, which would
                    // commit it.
                    if (NSGetterEvaluator.EvalPendingCollection(
                            keyOfPointer.keyOf.pointer, NSGetterEvaluator.PendingRead.Entry, scope, ctx, out receiver)
                        is { } pending)
                    {
                        if (copiesConstructorArgument)
                            assigned = NSGetterEvaluator.OwnedConstructorArgument(assigned, writeTarget, ctx);
                        object? entryKey = Eval(keyOfPointer.keyOf.key, scope, ctx);
                        if (pending is not NeoWriteBatch.PendingList)
                            PendingDictionaryTarget(pending, writeTarget.typeInfo)
                                .Set(client, entryKey, assigned, ctx);
                        else if (entryKey is string)
                            throw new NSGetterRuntimeError(ListIdAssignmentError);
                        else
                            new NeoListIndexWriteTarget(pending.Row.id, ToInt(entryKey, "List assignment index"), writeTarget.typeInfo, pending.Ownership)
                                .Write(client, assigned, ctx);
                        return;
                    }
                }
                else
                {
                    receiver = Eval(keyOfPointer.keyOf.pointer, scope, ctx);
                }
                if (NSGetterEvaluator.HasActiveSort(ctx))
                {
                    NSGetterEvaluator.AssertNotSorting(receiver, ctx);
                    // A constructor may assign an absent field while a comparer runs.
                    NSGetterEvaluator.AssertNotSorting(NSGetterEvaluator.EvaluateKeyOf(keyOfPointer, receiver, scope, ctx, missingAsNull: true), ctx);
                }
                AssignKeyOf(client, writeTarget, keyOfPointer, receiver, assigned, scope, ctx, copiesConstructorArgument: copiesConstructorArgument);
                return;
            }
            if (copiesConstructorArgument)
                assigned = NSGetterEvaluator.OwnedConstructorArgument(assigned, writeTarget, ctx);
            if (writeTarget.pointer is StaticMemberPointer staticPointer)
            {
                PrepareStaticReferenceAssignment(client, staticPointer, ref assigned, scope, ctx);
                // A scalar static writes through its binding, with no target to allocate.
                NeoStaticBinding binding = NSGetterEvaluator.ResolveStaticBinding(staticPointer.memberId, staticPointer.staticConstruction, ctx);
                if (NeoStaticMemberWriteTarget.IsScalar(binding, writeTarget.typeInfo))
                    NeoStaticMemberWriteTarget.WriteScalar(binding, client, assigned, ctx);
                else
                    new NeoStaticMemberWriteTarget(binding, writeTarget.typeInfo).Write(client, assigned, ctx);
                return;
            }
            ResolveTarget(client, writeTarget, scope, ctx).Write(client, assigned, ctx);
        }

        /// <param name="unboundChildId">
        /// The id an unbound class member slot's row is created at; a fresh id when null (P112 §4.1).
        /// </param>
        private static void AssignKeyOf(
            NeoClient client,
            WriteTarget writeTarget,
            KeyOfPointer keyOfPointer,
            object? receiver,
            object? assigned,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            string? unboundChildId = null,
            bool copiesConstructorArgument = false)
        {
            if (receiver is NeoSequences.IHostCollection host)
            {
                host.Invoke("SetItem", new[] { Eval(keyOfPointer.keyOf.key, scope, ctx), assigned }, ctx);
                return;
            }
            if (receiver is NSGetterEvaluator.CollectionView view)
                receiver = view.Source(ctx, write: true);
            NSGetterEvaluator.ObserveReleasedClass(assigned, ctx);
            // A constructing detached object stores its own copy of a local
            // list in a List slot, so that write copies nothing first.
            bool detachedListCopy = copiesConstructorArgument
                && receiver is NeoScriptObject { attachedId: null, constructing: true }
                && assigned is object?[];
            if (copiesConstructorArgument && !detachedListCopy)
                assigned = NSGetterEvaluator.OwnedConstructorArgument(assigned, writeTarget, ctx);
            if (keyOfPointer.memberId is string memberId
                && NSGetterEvaluator.FindRowClassIdByReference(receiver, ctx) is string receiverClassId
                && NSGetterEvaluator.SetterAt(keyOfPointer.keyOf, receiverClassId, memberId, ctx) is NSPropertyMember property
                && !NSGetterEvaluator.ContainsFrame(ctx.setterCallStack, property.id))
            {
                if (detachedListCopy)
                    assigned = NSGetterEvaluator.OwnedConstructorArgument(assigned, writeTarget, ctx);
                NSGetterEvaluator.WriteClassProperty(property, receiver!, assigned, ctx);
                return;
            }
            bool detachedCollection = NSGetterEvaluator.IsDetachedCollectionAlias(receiver);
            receiver = NSGetterEvaluator.RuntimeCollection(receiver, ctx);
            NSGetterEvaluator.InvalidateCollectionOrdering(receiver);
            ctx.allocationTracker.ActiveGeneratorRetention?.Mutation(receiver, assigned);
            // An object entry that cannot join its detached slot is written
            // through the owner's rows instead, before the index evaluates.
            if (NSGetterEvaluator.AsList(receiver) is { } slotEntries
                && NeoGeneratedTypesSupport.TryGetDetachedCollectionOrigin(slotEntries, out var entryOrigin)
                && !NeoGeneratedTypesSupport.TryPrepareDetachedListEntry(entryOrigin!, slotEntries, ref assigned))
            {
                receiver = NSGetterEvaluator.AttachDetachedCollection(slotEntries, ctx);
            }
            if (NSGetterEvaluator.AsList(receiver) is { } local && FindValueId(receiver, ctx) is null)
            {
                if (writeTarget.writability is WritabilityKind.ReadOnly or WritabilityKind.Immutable)
                    throw new NSGetterRuntimeError("Cannot assign an entry of a read-only collection.");
                int index = ToInt(Eval(keyOfPointer.keyOf.key, scope, ctx), "List assignment index");
                if (index < 0)
                    throw new NSGetterRuntimeError($"List assignment index {index} must be non-negative.");
                if (NSGetterEvaluator.RunsCode(keyOfPointer.keyOf.key))
                {
                    // The index's own code can grow the list, replace it or store it in a row.
                    object? current = NSGetterEvaluator.CurrentList(local, ctx);
                    if (NSGetterEvaluator.FindRowReference(current, ctx) is { } row)
                    {
                        new NeoListIndexWriteTarget(row.valueId, index, writeTarget.typeInfo, row.ownership)
                            .Write(client, assigned, ctx);
                        return;
                    }
                    local = NSGetterEvaluator.AsList(current)!;
                }
                if (index >= local.Length)
                    throw new NSGetterRuntimeError($"List assignment index {index} exceeds list length {local.Length}.");
                if (NeoGeneratedTypesSupport.TryGetDetachedCollectionOrigin(local, out var origin)
                    && origin!.owner.plan.slots[origin.index] is { entryMember: { } entryMember } slot)
                {
                    // Detached fields still obey stored-slot requirements before they acquire rows.
                    client.RequireStoredValue(entryMember, assigned, $"{slot.path}[{index}]", script: true);
                }
                if (writeTarget.typeInfo.type == MemberKind.List && assigned is object?[] list)
                    NSGetterEvaluator.CaptureRuntimeList(list);
                if (origin is not null)
                    NeoGeneratedTypesSupport.ReplaceDetachedListEntry(origin, local, index, assigned);
                else
                {
                    local[index] = assigned;
                    // A list that Add grows holds its entries apart from the snapshot just written.
                    if (CollectionVariable(keyOfPointer.keyOf.pointer) is not { } variable
                        || scope.ReadLocalList(variable)?.SetEntry(local, index, assigned) is not true)
                        NSGetterEvaluator.SetRuntimeListEntry(local, index, assigned);
                }
                NSGetterEvaluator.InvalidateCollectionEnumeration(local, ctx);
                // A getter that read the list hears the write, as it hears an Add.
                origin?.owner.MarkWritten(origin.index);
                return;
            }
            if (keyOfPointer.keyOf.pointer is VariablePointer receiverVariable
                && NeoStructuredLeafFieldWriteTarget.IsStructuredLeafValue(receiver)
                && FindValueId(receiver, ctx) == null)
            {
                AssignLocalLeafField(writeTarget, keyOfPointer, receiverVariable, receiver!, assigned, scope, ctx);
                return;
            }
            if (writeTarget.writability == WritabilityKind.Local
                && NSGetterEvaluator.AsList(receiver) is { } array
                && FindValueId(receiver, ctx) is null)
            {
                object? indexKey = Eval(keyOfPointer.keyOf.key, scope, ctx);
                if (indexKey is string)
                    throw new NSGetterRuntimeError(ListIdAssignmentError);
                int index = ToInt(indexKey, "List assignment index");
                if (index < 0 || index >= array.Length)
                    throw NeoCollectionErrors.ListIndexRange();
                array[index] = assigned;
                NSGetterEvaluator.InvalidateCollectionEnumeration(array, ctx);
                return;
            }
            if ((writeTarget.writability is WritabilityKind.Local or WritabilityKind.Runtime || detachedCollection)
                && receiver is not NeoScriptObject
                && receiver is IDictionary<string, object?> dictionary
                && FindValueId(receiver, ctx) is null)
            {
                if (writeTarget.writability is WritabilityKind.ReadOnly or WritabilityKind.Immutable)
                    throw new NSGetterRuntimeError("Cannot assign an entry of a read-only collection.");
                object? dictionaryKey = Eval(keyOfPointer.keyOf.key, scope, ctx);
                // The key's own code can store the dictionary in a row.
                if (NSGetterEvaluator.RunsCode(keyOfPointer.keyOf.key)
                    && NSGetterEvaluator.FindRowReference(NSGetterEvaluator.RuntimeCollection(receiver, ctx), ctx) is { } row)
                {
                    new NeoDictionaryEntryWriteTarget(row.valueId, dictionaryKey, writeTarget.typeInfo,
                        row.EntryMember(client), row.ownership, row.CollectionMember(client) as DictionaryMember)
                        .Write(client, assigned, ctx);
                    return;
                }
                if (writeTarget.typeInfo.type == MemberKind.List && assigned is object?[] list)
                    NSGetterEvaluator.CaptureRuntimeList(list);
                if (dictionary is RuntimeDictionary typed)
                    typed.SetKey(dictionaryKey, assigned);
                else
                {
                    int count = dictionary.Count;
                    dictionary[ToStringKey(dictionaryKey, "Dictionary assignment key")] = assigned;
                    if (dictionary.Count != count)
                        NSGetterEvaluator.InvalidateCollectionEnumeration(dictionary, ctx);
                }
                return;
            }
            if (receiver is NeoScriptObject { attachedId: null } detached
                && WritesSessionTarget(writeTarget.writability)
                && Eval(keyOfPointer.keyOf.key, scope, ctx) is string key
                && NSGetterEvaluator.TryWriteDetachedMember(detached, key, assigned, ctx, keyOfPointer.keyOf))
            {
                return;
            }
            if (detachedListCopy)
                assigned = NSGetterEvaluator.OwnedConstructorArgument(assigned, writeTarget, ctx);
            if (PrepareReferenceAssignment(client, writeTarget, keyOfPointer, receiver, ref assigned, scope, ctx))
                return;
            if (writeTarget.typeInfo.type is MemberKind.List or MemberKind.Set or MemberKind.Dictionary)
                NSGetterEvaluator.ObserveReleasedOwner(receiver, ctx);
            NeoResolvedWriteTarget target = ResolveKeyOfWriteTarget(client, writeTarget, keyOfPointer, receiver, scope, ctx, rent: true);
            if (target is NeoClassMemberWriteTarget rented)
            {
                WriteRented(client, rented, assigned, unboundChildId, ctx);
                return;
            }
            try
            {
                target.Write(client, assigned, ctx);
            }
            finally
            {
                (target as NeoStructuredLeafFieldWriteTarget)?.Release();
            }
        }

        private static void CoerceLocalNumeric(ref object? value, ref double number, TypeInfo type, NSGetterEvaluator.Context ctx)
        {
            if (NSGetterEvaluator.ArithmeticValue.IsBare(value))
            {
                if (type.type == MemberKind.Float)
                    number = (float)number;
                else if (type.type == MemberKind.Decimal)
                    value = NSGetterEvaluator.CoerceDecimalOperand(number, "local binding");
                return;
            }
            value = NSGetterEvaluator.CoerceNumericBinding(value, type, "local binding", ctx);
        }

        /// <summary>
        /// The value a local is about to hold. Only a materializing root
        /// measures which reads it came from.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static object? EvaluateLocal(
            Pointer pointer,
            string localId,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            out double number) =>
            scope.MaterializesRoot
                ? EvaluateTaintedLocal(pointer, localId, scope, ctx, out number)
                : NSGetterEvaluator.EvaluateValue(pointer, scope, ctx, out number);

        private static object? EvaluateTaintedLocal(
            Pointer pointer,
            string localId,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            out double number)
        {
            var taint = NeoClient.BeginLocalTaint();
            object? value = NSGetterEvaluator.EvaluateValue(pointer, scope, ctx, out number);
            NeoClient.EndLocalTaint(taint, localId);
            return value;
        }

        private static void AssignLocal(
            AssignInstruction instruction,
            VariablePointer variablePointer,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx)
        {
            if (NSGetterEvaluator.HasActiveSort(ctx))
                NSGetterEvaluator.AssertNotSorting(Eval(variablePointer, scope, ctx), ctx);
            // A counter's step needs no operand or result evaluation.
            else if ((instruction.step > 0 || instruction.step == 0 && ResolveStep(instruction, variablePointer))
                && scope.TryStepOwnNumber(variablePointer, instruction.stepBy))
                return;
            // An accumulation such as s += n reads its two number slots
            // directly, as the operation's own operand reads would.
            else if (instruction.compound >= 0 && TryCompoundLocal(instruction, variablePointer, scope))
                return;
            // Text built a literal at a time. Its own text reads as is when
            // no held release waits on the read, as ReadLocalValue's does.
            else if (instruction.appendText is string suffix
                && !ctx.client.HoldsScriptReleases
                && scope.TryAppendOwnText(variablePointer, suffix))
                return;
            // A vector rewrites the buffer its local's slot owns.
            else if (instruction.vectorLane >= 0 && TryAssignVector(instruction, variablePointer, scope, ctx))
                return;
            // A number stays unboxed into the local, as a declaration's does.
            object? local;
            double number;
            if (instruction.compound == 2 && scope.TryReadCompoundTarget(variablePointer, out double left))
                local = EvaluateCompound(instruction, left, scope, ctx, out number);
            else
                local = EvaluateLocal(instruction.pointer, variablePointer.variableId, scope, ctx, out number);
            if (IsReadOnly(instruction.target))
            {
                throw new NSGetterRuntimeError(
                    "Cannot assign to a read-only NeoScript binding.");
            }
            // The usual assignment: a number into a local that holds one.
            if (NSGetterEvaluator.ArithmeticValue.IsBare(local))
            {
                MemberKind kind = instruction.target.typeInfo.type;
                if (kind != MemberKind.Decimal && scope.TryAssignNumber(variablePointer, kind == MemberKind.Float ? (float)number : number))
                    return;
            }
            // Text into a String local: coercion leaves it as it is.
            else if (local is string text
                && instruction.target.typeInfo.type == MemberKind.String
                && scope.TryAssignText(variablePointer, text))
            {
                return;
            }
            StoreLocal(instruction.target, variablePointer, scope, ctx, local, number);
        }

        private static void StoreLocal(WriteTarget target, VariablePointer variablePointer, NeoScriptScope scope,
            NSGetterEvaluator.Context ctx, object? local, double number)
        {
            if (scope.TryGetReadOnlyError(variablePointer.variableId, out string? readOnlyError))
            {
                throw new NSGetterRuntimeError(readOnlyError!);
            }
            CoerceLocalNumeric(ref local, ref number, target.typeInfo, ctx);
            scope.Assign(variablePointer, local, number);
        }

        /// <summary>
        /// Whether <paramref name="instruction"/> adds a whole literal to, or
        /// subtracts one from, the Int local it assigns, wrapping as
        /// unchecked int arithmetic does. Undecided until the literal's
        /// first evaluation has resolved its number.
        /// </summary>
        private static bool ResolveStep(AssignInstruction instruction, VariablePointer variablePointer)
        {
            if (instruction.target.typeInfo.type == MemberKind.String)
            {
                ResolveAppend(instruction, variablePointer);
                return false;
            }
            if (instruction.target.typeInfo.type != MemberKind.Int
                || IsReadOnly(instruction.target)
                || instruction.pointer is not OperationPointer { operation: ArithmeticOperation { arithmetic: { } info } }
                || info.pointers.Length != 2
                || info.numeric != ArithmeticNumeric.Int
                || info.isDecimal == true
                || info.isChecked == true
                || info.type != ArithmeticOpKind.Addition && info.type != ArithmeticOpKind.Subtraction
                || info.pointers[0] is not VariablePointer operand
                || operand.variableId != variablePointer.variableId
                || info.pointers[1] is not ValuePointer literal)
            {
                instruction.step = -1;
                return false;
            }
            if (!literal.primitiveResolved)
                return false;
            if (!literal.primitiveIsNumber)
            {
                instruction.step = -1;
                return false;
            }
            long by = NeoInt32.Wrap(literal.primitiveNumber);
            instruction.stepBy = info.type == ArithmeticOpKind.Addition ? by : -by;
            instruction.step = 1;
            return true;
        }

        /// <summary>
        /// Runs <c>s = s op x</c> for a resolved compound shape whose two
        /// operands are number slots or a number literal, as EvalArithmetic
        /// and TryAssignNumber would. Reading a number slot has no effects,
        /// so false, having stored nothing, leaves the general path to run.
        /// </summary>
        private static bool TryCompoundLocal(AssignInstruction instruction, VariablePointer target, NeoScriptScope scope)
        {
            if (instruction.compound == 0 && !ResolveCompound(instruction, target) || instruction.compound != 1)
                return false;
            ArithmeticOpInfo info = ((ArithmeticOperation)((OperationPointer)instruction.pointer).operation).arithmetic;
            return scope.TryCompoundNumber(target, info.pointers[1], info);
        }

        /// <summary>
        /// The value of <c>s op x</c> for a compound shape whose operand x is
        /// any expression, given s as read before x: EvalArithmetic's result,
        /// as reading s and then evaluating x as its operand would. EvaluateValue
        /// runs EvalArithmetic itself, with no trace position of its own.
        /// </summary>
        /// <returns><see cref="NSGetterEvaluator.ArithmeticValue.BareNumber"/> when <paramref name="number"/> holds the value.</returns>
        private static object? EvaluateCompound(
            AssignInstruction instruction,
            double left,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            out double number)
        {
            ArithmeticOpInfo info = ((ArithmeticOperation)((OperationPointer)instruction.pointer).operation).arithmetic;
            object? right = NSGetterEvaluator.EvaluateOperand(info.pointers[1], scope, ctx, out double rightNumber);
            if (NSGetterEvaluator.ArithmeticValue.IsBare(right) && NSGetterEvaluator.TryApplyNumberStep(info, left, rightNumber, out number))
                return ctx.bareNumber;
            return NSGetterEvaluator.ArithmeticOfValues(info, ctx.bareNumber, left, right, rightNumber, ctx, out number);
        }

        /// <summary>
        /// Whether <paramref name="instruction"/> assigns its Int or Float
        /// local an unchecked add, subtract or multiply of that local and
        /// another local or a number literal, of the local's own numeric
        /// type. Its result then needs no coercion. Undecided until a
        /// literal's first evaluation has resolved its number. Any other
        /// operand takes <see cref="EvaluateCompound"/> (compound 2).
        /// </summary>
        private static bool ResolveCompound(AssignInstruction instruction, VariablePointer variablePointer)
        {
            MemberKind kind = instruction.target.typeInfo.type;
            ArithmeticNumeric numeric = kind == MemberKind.Int ? ArithmeticNumeric.Int : ArithmeticNumeric.Float;
            if (kind != MemberKind.Int && kind != MemberKind.Float
                || IsReadOnly(instruction.target)
                || instruction.pointer is not OperationPointer { operation: ArithmeticOperation { arithmetic: { } info } }
                || info.pointers.Length != 2
                || info.numeric != numeric
                || info.isDecimal == true
                || info.isChecked == true
                || info.type != ArithmeticOpKind.Addition
                    && info.type != ArithmeticOpKind.Subtraction
                    && info.type != ArithmeticOpKind.Multiplication
                || info.pointers[0] is not VariablePointer operand
                || operand.variableId != variablePointer.variableId)
            {
                instruction.compound = -1;
                return false;
            }
            if (info.pointers[1] is not (VariablePointer or ValuePointer))
            {
                instruction.compound = 2;
                return false;
            }
            if (info.pointers[1] is ValuePointer literal)
            {
                if (!literal.primitiveResolved)
                    return false;
                if (!literal.primitiveIsNumber)
                {
                    instruction.compound = -1;
                    return false;
                }
            }
            instruction.compound = 1;
            return true;
        }

        /// <summary>
        /// Records the text literal <paramref name="instruction"/> appends to
        /// the String local it assigns, untyped, as <c>s = s + "a"</c> does.
        /// Undecided until the literal's first evaluation has resolved it.
        /// </summary>
        private static void ResolveAppend(AssignInstruction instruction, VariablePointer variablePointer)
        {
            if (IsReadOnly(instruction.target)
                || instruction.pointer is not OperationPointer { operation: ArithmeticOperation { arithmetic: { } info } }
                || info.pointers.Length != 2
                || info.numeric is not null
                || info.isDecimal == true
                || info.type != ArithmeticOpKind.Addition
                || info.pointers[0] is not VariablePointer operand
                || operand.variableId != variablePointer.variableId
                || info.pointers[1] is not ValuePointer literal)
            {
                instruction.step = -1;
                return;
            }
            if (!literal.primitiveResolved)
                return;
            instruction.step = -1;
            instruction.appendText = literal.primitive as string;
        }

        /// <summary>
        /// <c>local.y++</c> on a local that holds a structured leaf no row backs
        /// (e.g. <c>Vector2Int progress = new(0, 0)</c>). Vector component
        /// writes retain the local object's identity, including its aliases.
        /// </summary>
        private static void AssignLocalLeafField(
            WriteTarget writeTarget,
            KeyOfPointer keyOfPointer,
            VariablePointer receiverVariable,
            object receiver,
            object? assigned,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx)
        {
            if (IsReadOnly(writeTarget))
            {
                throw new NSGetterRuntimeError(
                    "Cannot assign to a read-only NeoScript binding.");
            }
            if (scope.TryGetReadOnlyError(receiverVariable.variableId, out string? readOnlyError))
            {
                throw new NSGetterRuntimeError(readOnlyError!);
            }
            string field = ToStringKey(Eval(keyOfPointer.keyOf.key, scope, ctx), "Structured leaf field name");
            object composed = NeoStructuredLeafFieldWriteTarget.ComposeLocalField(receiver, field, writeTarget.typeInfo, assigned);
            if (receiver is NeoVector2Value vector && composed is NeoVector2Value updated)
            {
                // Local aliases share component writes; replacing the whole vector still rebinds the local.
                vector.x = updated.x;
                vector.y = updated.y;
                if (vector is NeoVector3Value vector3 && updated is NeoVector3Value updated3)
                    vector3.z = updated3.z;
                return;
            }
            scope.Assign(receiverVariable, composed);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsReadOnly(WriteTarget target)
        {
            if (target.readOnly == 0)
                target.readOnly = target.writability == WritabilityKind.ReadOnly ? (sbyte)1 : (sbyte)-1;
            return target.readOnly > 0;
        }

        // Its own method so the exception region stays off ExecuteAssign's frame.
        private static void WriteRented(
            NeoClient client,
            NeoClassMemberWriteTarget target,
            object? value,
            string? unboundChildId,
            NSGetterEvaluator.Context ctx)
        {
            try
            {
                target.unboundChildId = unboundChildId;
                target.Write(client, value, ctx);
            }
            finally
            {
                target.Release();
            }
        }

        /// <summary>
        /// Writabilities that resolve to a Session target, the only store a
        /// detached object's slots stand in for.
        /// </summary>
        private static bool WritesSessionTarget(string? writability) =>
            writability is null
                or WritabilityKind.Session
                or WritabilityKind.ImmutableToSessionLookup
                or WritabilityKind.Local
                or WritabilityKind.Runtime;

        private static void MarkReadOnlyBinding(
            NeoScriptScope scope,
            string variableId,
            string error)
        {
            scope.MarkReadOnly(variableId, error);
        }

        private static void UnmarkReadOnlyBinding(
            NeoScriptScope scope,
            string variableId)
        {
            scope.UnmarkReadOnly(variableId);
        }

        /// <summary>
        /// Executes <c>action += listener</c> / <c>action -= listener</c>
        /// (P62 §3.2). A subscription is an ordinary member-value write: read
        /// the current listener set, apply the set operation keyed by the
        /// listener's <c>(memberId, valueId)</c> identity, then write the full
        /// post-mutation value back through the same target an assign uses.
        /// Adding a present identity and removing an absent one are both
        /// no-ops, so a re-executed subscription path cannot double-subscribe.
        /// </summary>
        private static void ExecuteActionListener(
            NeoClient client,
            ActionListenerInstruction instruction,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx)
        {
            bool add = instruction is AddActionListenerInstruction;
            string operatorLabel = add ? "+=" : "-=";
            NeoDelegateValue listener = ResolveListenerTarget(
                Eval(instruction.listener, scope, ctx),
                operatorLabel);

            NeoResolvedWriteTarget target = ResolveTarget(
                client,
                instruction.target,
                scope,
                ctx);
            NeoActionValue current = ReadActionValue(
                target.ReadCurrentValue(client, ctx),
                operatorLabel);

            var next = new NeoActionValue();
            bool present = false;
            foreach (NeoDelegateValue existing in current.listeners)
            {
                bool matches = NSGetterEvaluator.DelegateEquals(existing, listener, ctx);
                if (matches)
                    present = true;
                if (matches && !add)
                    continue;
                next.listeners.Add(existing);
            }
            if (add)
            {
                if (present)
                    return;
                // The evaluated pointer may be a live captured value carrying
                // the subscribing row's lexical environment. Persist the
                // identity fields only, exactly as every other write path does
                // (NeoMemberActionWritable.AddListener, MemberValueFactory,
                // NeoClient.CloneValueRow).
                next.listeners.Add(listener.PersistedCopy());
            }
            else if (!present)
            {
                return;
            }
            target.Write(client, next, ctx);
        }

        private static NeoDelegateValue ResolveListenerTarget(
            object? evaluated,
            string operatorLabel)
        {
            NeoDelegateValue? listener = evaluated switch
            {
                NeoDelegateValue typed => typed,
                JObject json => json.ToObject<NeoDelegateValue>(NeoInterningJsonReader.ProjectSerializer),
                _ => null,
            };
            if (listener is null)
            {
                throw new NSGetterRuntimeError(
                    $"NSAction '{operatorLabel}' requires a member-target listener; the right-hand side evaluated to {NeoDiagnostic.NameOf(evaluated)}.");
            }
            if (listener.IsClosure || !listener.IsMemberTarget)
            {
                throw new NSGetterRuntimeError(
                    $"NSAction '{operatorLabel}' requires a member-target listener; a closure has no identity to deduplicate or remove by.");
            }
            return listener;
        }

        private static NeoActionValue ReadActionValue(
            object? current,
            string operatorLabel)
        {
            switch (current)
            {
                case null:
                    // The empty set is an action's rest state, so an absent
                    // stored value subscribes onto a fresh listener set.
                    return new NeoActionValue();
                case NeoActionValue typed:
                    return typed;
                case JObject json:
                    return json.ToObject<NeoActionValue>(NeoInterningJsonReader.ProjectSerializer) ?? new NeoActionValue();
                default:
                    throw new NSGetterRuntimeError(
                        $"NSAction '{operatorLabel}' target holds {NeoDiagnostic.NameOf(current)}, which is not a listener set.");
            }
        }

        private static void ExecuteCollectionCall(
            NeoClient client,
            CollectionCallInstruction instruction,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            ExpressionResumeState expressionState,
            int instructionIndex)
        {
            if (TryAddToUnreadList(instruction, scope, ctx, expressionState))
                return;
            if (instruction.mutation is CollectionMutationKind.Sort or CollectionMutationKind.Reverse)
            {
                object? receiver = instruction.target.pointer is KeyOfPointer key ? Eval(key.keyOf.pointer, scope, ctx) : null;
                object? value = instruction.target.pointer is KeyOfPointer keyOf ? NSGetterEvaluator.EvaluateKeyOf(keyOf, receiver, scope, ctx) : Eval(instruction.target.pointer, scope, ctx);
                value = NSGetterEvaluator.RuntimeCollection(value, ctx);
                NSGetterEvaluator.AssertNotSorting(value, ctx);
                if (instruction.target.typeInfo.type != MemberKind.List)
                    throw new NSGetterRuntimeError($"{instruction.mutation} requires a list target.");
                var reordered = instruction.mutation == CollectionMutationKind.Sort
                    ? NSGetterEvaluator.SortCollection(value, instruction, scope, ctx)
                    : NSGetterEvaluator.ReverseCollection(value, instruction, scope, ctx);
                NSGetterEvaluator.InvalidateCollectionOrdering(value);
                if (value is object?[] local && FindValueId(value, ctx) is null)
                {
                    Array.Copy(reordered, local, reordered.Length);
                    NSGetterEvaluator.CommitRuntimeListSnapshot(local);
                    NSGetterEvaluator.InvalidateCollectionEnumeration(local, ctx);
                    if (CollectionVariable(instruction.target.pointer) is { } variable)
                        scope.Assign(variable, local);
                }
                else
                    ResolveCollectionValueMutation(client, instruction, scope, ctx, value, receiver)
                        .Apply(client, instruction, scope, ctx, reordered);
                return;
            }
            // P127 §9.6. Without a comparer, a key-equivalent entry type
            // removes by key and identity, as a site without equality does.
            if (instruction.mutation == CollectionMutationKind.Remove && instruction.equality is not null
                && instruction.target.typeInfo.type == MemberKind.List
                && !NSGetterEvaluator.KeepsKeyPath(instruction.equality, ctx))
            {
                object? receiver = instruction.target.pointer is KeyOfPointer key ? Eval(key.keyOf.pointer, scope, ctx) : null;
                object? value = instruction.target.pointer is KeyOfPointer field ? NSGetterEvaluator.EvaluateKeyOf(field, receiver, scope, ctx) : Eval(instruction.target.pointer, scope, ctx);
                value = NSGetterEvaluator.RuntimeCollection(value, ctx);
                NSGetterEvaluator.AssertNotSorting(value, ctx);
                object? candidate = NSGetterEvaluator.CoerceNumericBinding(Eval(instruction.args[0], scope, ctx), EntryTypeInfo(instruction.target.typeInfo), "collection mutation entry", ctx);
                var equality = NSGetterEvaluator.BindEquality(instruction.equality, scope, ctx);
                int index = NSGetterEvaluator.EqualityIndexOf(value, candidate, equality, false, ctx);
                if (index < 0)
                    return;
                var remove = new CollectionCallInstruction { target = instruction.target, mutation = CollectionMutationKind.RemoveAt, args = Array.Empty<Pointer>() };
                ResolveCollectionValueMutation(client, remove, scope, ctx, value, receiver).Apply(client, remove, scope, ctx, new object?[] { (double)index });
                return;
            }
            if (NSGetterEvaluator.HasActiveSort(ctx))
                NSGetterEvaluator.AssertNotSorting(Eval(instruction.target.pointer, scope, ctx), ctx);
            CollectionMutation mutate;
            if (!expressionState.Recording)
            {
                mutate = ResolveCollectionMutation(client, instruction, scope, ctx);
            }
            else
            {
                // A frame that may suspend keeps the receiver it resolved, so
                // a resumed call does not read it again.
                string receiverKey = "collection-receiver:" + instructionIndex;
                if (expressionState.TryGet(receiverKey, out object? cached, out _))
                    mutate = (CollectionMutation)cached!;
                else
                {
                    mutate = ResolveCollectionMutation(client, instruction, scope, ctx);
                    expressionState.StoreValue(receiverKey, mutate);
                }
            }
            // An argument's own code can assign the slot another collection. The
            // call still changes the one its receiver named.
            NeoClient.CollectionCallTarget? call = mutate.Stored is { } stored && NSGetterEvaluator.RunsCode(instruction.args)
                ? client.BeginCollectionCall(stored.ownership, stored.rowId)
                : null;
            bool detachedCall = mutate.DetachedOwner is not null && NSGetterEvaluator.RunsCode(instruction.args);
            if (detachedCall)
                client.BeginDetachedListCall(mutate.DetachedOwner!, mutate.slotIndex);
            // Every mutation reads its arguments without keeping the array.
            object?[] args = NeoArgumentArrays.Rent(instruction.args.Length);
            try
            {
                int entryArgument = instruction.mutation switch
                {
                    CollectionMutationKind.Add => instruction.target.typeInfo.type == MemberKind.Dictionary ? 1 : 0,
                    CollectionMutationKind.Insert => 1,
                    CollectionMutationKind.Remove when instruction.target.typeInfo.type != MemberKind.Dictionary => 0,
                    _ => -1,
                };
                TypeInfo? entryType = entryArgument >= 0 ? EntryTypeInfo(instruction.target.typeInfo) : null;
                for (int i = 0; i < instruction.args.Length; i++)
                    args[i] = i == entryArgument && instruction.mutation is CollectionMutationKind.Add or CollectionMutationKind.Insert
                        ? NSGetterEvaluator.EvaluateCollectionInsertionArgument(instruction.args[i], entryType!, scope, ctx)
                        : Eval(instruction.args[i], scope, ctx);
                if (entryArgument >= 0)
                    args[entryArgument] = NSGetterEvaluator.CoerceNumericBinding(args[entryArgument], entryType, "collection mutation entry", ctx);
                if (instruction.target.typeInfo is CollectionTypeInfo { type: MemberKind.Dictionary, keyEnumId: not null }
                    && instruction.mutation is CollectionMutationKind.Add or CollectionMutationKind.Remove
                    && args[0] is object?[] { Length: 1 } option)
                    args[0] = option[0];
                if (call?.replaced is { } replaced)
                    mutate = CollectionMutation.Local(replaced);
                else if (call is not null && mutate.Stored is { } original
                    && (call.ownership != original.ownership || call.valueId != original.rowId))
                {
                    mutate = CollectionMutation.Target(ResolveCollectionRow(client, instruction.target.typeInfo,
                        call.ownership, call.valueId, original.Declaration, null));
                }
                if (detachedCall)
                {
                    detachedCall = false;
                    if (client.EndDetachedListCall() is { } released)
                        mutate = CollectionMutation.Local(released);
                }
                // Statement calls, unlike the boolean Add expression, have
                // not probed the set yet. A duplicate needs no write batch.
                if (instruction.mutation == CollectionMutationKind.Add && mutate.TrySkipDuplicateAdd(client, args[0]))
                    return;
                mutate.Apply(client, instruction, scope, ctx, args);
            }
            finally
            {
                if (call is not null)
                    client.EndCollectionCall(call);
                if (detachedCall)
                    client.EndDetachedListCall();
                NeoArgumentArrays.Return(args);
            }
        }

        /// <summary>
        /// A List Add to a slot local's list that no read holds, in the
        /// general path's order without its argument array or dispatch:
        /// resolve the list, evaluate and coerce the entry, notify generator
        /// retention, add, store. False, having done nothing, otherwise.
        /// </summary>
        private static bool TryAddToUnreadList(
            CollectionCallInstruction instruction,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            ExpressionResumeState expressionState)
        {
            if (instruction.mutation != CollectionMutationKind.Add
                || instruction.target.typeInfo.type != MemberKind.List
                || instruction.args.Length != 1
                || expressionState.Recording
                || CollectionVariable(instruction.target.pointer) is not { } variable
                || NSGetterEvaluator.HasActiveSort(ctx))
                return false;
            LocalList? own = scope.ReadOwnLocalList(variable);
            if ((own ?? scope.ReadLocalList(variable)) is not { Read: false } list)
                return false;
            TypeInfo entryType = EntryTypeInfo(instruction.target.typeInfo);
            object? entry;
            // A number local reads as EvalVariable boxes it, and runs no code
            // that could rebind the list's slot.
            bool rebinds = true;
            if (instruction.args[0] is VariablePointer argument
                && scope.TryReadOwnNumber(argument, out double number))
            {
                entry = NSGetterEvaluator.Box(number);
                rebinds = false;
            }
            else
                entry = NSGetterEvaluator.EvaluateCollectionInsertionArgument(instruction.args[0], entryType, scope, ctx);
            entry = NSGetterEvaluator.CoerceNumericBinding(entry, entryType, "collection mutation entry", ctx);
            ctx.allocationTracker.ActiveGeneratorRetention?.Mutation(list, entry);
            list.Add(entry);
            // The frame's own slot still holds the list, so storing it again changes nothing.
            if (own is null || rebinds)
                StoreLocalList(scope, variable, list);
            return true;
        }

        /// <summary>
        /// A collection call's receiver, resolved before its arguments
        /// evaluate. A struct: an immediate frame applies it in place, and
        /// only a frame that may suspend boxes it into its resume state.
        /// </summary>
        private readonly struct CollectionMutation
        {
            private enum Kind
            {
                // A detached object's List slot; subject is the object.
                DetachedList,
                // A local collection value; subject is the value.
                Local,
                // Subject is the resolved target.
                Target,
                // A static member with no bound row yet.
                UnboundStatic,
                // Subject is a local list no read holds.
                UnreadList,
            }

            private readonly Kind kind;
            private readonly object? subject;
            internal readonly int slotIndex;

            private CollectionMutation(Kind kind, object? subject, int slotIndex = -1)
            {
                this.kind = kind;
                this.subject = subject;
                this.slotIndex = slotIndex;
            }

            internal static CollectionMutation DetachedList(NeoScriptObject owner, int slotIndex) =>
                new(Kind.DetachedList, owner, slotIndex);

            internal static CollectionMutation Local(object? local) => new(Kind.Local, local);

            internal static CollectionMutation Unread(LocalList list) => new(Kind.UnreadList, list);

            internal static CollectionMutation Target(NeoResolvedCollectionTarget target) => new(Kind.Target, target);

            internal static CollectionMutation UnboundStatic() => new(Kind.UnboundStatic, null);

            /// <summary>The stored collection this mutates, when it is one.</summary>
            internal NeoResolvedCollectionTarget? Stored => subject as NeoResolvedCollectionTarget;

            /// <summary>The object with no row yet whose List slot this mutates, when it is one.</summary>
            internal NeoScriptObject? DetachedOwner => kind == Kind.DetachedList ? (NeoScriptObject)subject! : null;

            internal bool TrySkipDuplicateAdd(NeoClient client, object? value) =>
                kind == Kind.Target && subject is NeoListWriteTarget list && list.TrySkipDuplicateAdd(client, value);

            internal void Apply(
                NeoClient client,
                CollectionCallInstruction instruction,
                NeoScriptScope scope,
                NSGetterEvaluator.Context ctx,
                object?[] args)
            {
                if (kind is Kind.Local or Kind.UnreadList or Kind.DetachedList
                    && instruction.mutation is CollectionMutationKind.Add or CollectionMutationKind.Insert)
                    ctx.allocationTracker.ActiveGeneratorRetention?.Mutation(subject,
                        args[instruction.target.typeInfo.type == MemberKind.Dictionary || instruction.mutation == CollectionMutationKind.Insert ? 1 : 0]);
                switch (kind)
                {
                    case Kind.DetachedList:
                        {
                            var owner = (NeoScriptObject)subject!;
                            if (owner.attachedId is null
                                && NeoGeneratedTypesSupport.TryAddDetachedListEntry(owner, slotIndex, args[0]))
                                return;
                            ResolveDetachedCollectionTarget(client, owner, slotIndex, instruction.target.typeInfo, ctx)
                                .Mutate(client, instruction.mutation, args, instruction.reference, ctx);
                            return;
                        }
                    case Kind.Local:
                        {
                            var variable = CollectionVariable(instruction.target.pointer);
                            NSGetterEvaluator.InvalidateCollectionOrdering(subject);
                            // A plain set reads back as itself, so the second
                            // resolution and ordering reset below are no-ops.
                            if (subject is RuntimeSet plainSet && NSGetterEvaluator.IsPlainLocalSet(plainSet, ctx))
                            {
                                object? mutatedSet = MutateLocalCollection(
                                    plainSet, instruction.target.typeInfo, instruction.mutation, args, instruction.reference, ctx);
                                if (variable is not null)
                                    scope.Assign(variable, mutatedSet);
                                return;
                            }
                            if (variable is null && IsLocalListAdd(instruction)
                                && NSGetterEvaluator.TryGrowRuntimeList(subject, args[0], ctx))
                                return;
                            // Arguments may mutate this same list after receiver resolution.
                            object? local = NSGetterEvaluator.RuntimeCollection(subject, ctx);
                            if (FindValueId(local, ctx) is not null)
                            {
                                // An argument stored the list in a slot, which writes through its row.
                                ResolveCollectionValueMutation(client, instruction, scope, ctx, local).Apply(client, instruction, scope, ctx, args);
                                return;
                            }
                            NSGetterEvaluator.InvalidateCollectionOrdering(local);
                            if (local is object?[] list && IsLocalListAdd(instruction))
                            {
                                // The list a read holds keeps growing in place.
                                LocalList? held = variable is null ? null : scope.ReadLocalList(variable);
                                if (held is not null && held.IsSnapshot(list))
                                {
                                    ctx.allocationTracker.ActiveGeneratorRetention?.Mutation(held, args[0]);
                                    held.Add(args[0]);
                                }
                                else
                                    held = new LocalList(list, args[0], NSGetterEvaluator.CollectionEntryMember(list, ctx), NSGetterEvaluator.HoldsValues(list));
                                NSGetterEvaluator.AdvanceRuntimeList(list, held);
                                NSGetterEvaluator.InvalidateCollectionEnumeration(list, ctx);
                                if (variable is not null)
                                    StoreLocalList(scope, variable, held);
                                return;
                            }
                            object? mutated = MutateLocalCollection(
                                local, instruction.target.typeInfo, instruction.mutation, args, instruction.reference, ctx);
                            if (local is object?[] before && mutated is object?[] after
                                && (before.Length != after.Length || instruction.mutation == CollectionMutationKind.Clear))
                                NSGetterEvaluator.InvalidateCollectionEnumeration(before, ctx);
                            NSGetterEvaluator.ReplaceRuntimeList(local, mutated);
                            if (variable is not null)
                                scope.Assign(variable, mutated);
                            return;
                        }
                    case Kind.UnreadList:
                        {
                            var list = (LocalList)subject!;
                            list.Add(args[0]);
                            StoreLocalList(scope, CollectionVariable(instruction.target.pointer)!, list);
                            return;
                        }
                    case Kind.Target:
                        ((NeoResolvedCollectionTarget)subject!).Mutate(client, instruction.mutation, args, instruction.reference, ctx);
                        return;
                    default:
                        if (!TryMutateUnboundStatic(client, instruction,
                                (StaticMemberPointer)instruction.target.pointer, args, scope, ctx))
                            ResolveCollectionTarget(client, instruction.target, scope, ctx)
                                .Mutate(client, instruction.mutation, args, instruction.reference, ctx);
                        return;
                }
            }
        }

        private static CollectionMutation ResolveCollectionMutation(
            NeoClient client,
            CollectionCallInstruction instruction,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx)
        {
            if (instruction.target.pointer is DerefPointer && ctx.allocationTracker.LocalSelections is { } selections)
            {
                object? value = Eval(instruction.target.pointer, scope, ctx);
                if (selections.Find(value) is not null && NSGetterEvaluator.FindRowReference(value, ctx) is null)
                    return CollectionMutation.Local(value);
                return ResolveCollectionValueMutation(client, instruction, scope, ctx, value);
            }
            if (CollectionVariable(instruction.target.pointer) is { } variablePointer)
            {
                // Nothing else can hold a list no read has taken, so its Add
                // skips the snapshot the checks below would copy.
                if (IsLocalListAdd(instruction) && scope.ReadLocalList(variablePointer) is { Read: false } unread)
                    return CollectionMutation.Unread(unread);
                // Resolving an alias of a pending collection reads it, which
                // would store it on every mutation.
                if (client.PendingScriptWrites is { HasCollections: true } aliasBatch
                    && NSGetterEvaluator.FindPendingTarget(variablePointer, scope, ctx, out _, out _, out _) is { } pendingAlias)
                    return CollectionMutation.Target(PendingTarget(client, aliasBatch, pendingAlias, instruction.target.typeInfo));
                if (!scope.TryGetValue(variablePointer.variableId, out var local))
                    throw new NSGetterRuntimeError($"Variable '{variablePointer.variableId}' is not in scope");
                // A plain local set is its own collection and has no value id.
                if (local is RuntimeSet plainSet && NSGetterEvaluator.IsPlainLocalSet(plainSet, ctx))
                    return CollectionMutation.Local(plainSet);
                if (local is null && instruction.target.pointer is ForceUnwrapPointer)
                    Eval(instruction.target.pointer, scope, ctx); // Preserve the typed null error before arguments.
                local = NSGetterEvaluator.RuntimeCollection(local, ctx);
                if (local is object?[] aliased
                    && NeoGeneratedTypesSupport.TryGetDetachedCollectionOrigin(aliased, out var origin))
                {
                    NeoScriptObject owner = origin!.owner;
                    if (owner.attachedId is null
                        && instruction.mutation == CollectionMutationKind.Add
                        && WritesSessionTarget(instruction.target.writability))
                        return CollectionMutation.DetachedList(owner, origin.index);
                    NSGetterEvaluator.ForwardDetached(owner, ctx);
                    local = Eval(variablePointer, scope, ctx);
                }
                if (local is not (object?[] or RuntimeSet or IDictionary<string, object?>) || FindValueId(local, ctx) is null)
                    return CollectionMutation.Local(local);
                return CollectionMutation.Target(ResolveCollectionTarget(client, new WriteTarget
                {
                    pointer = instruction.target.pointer,
                    typeInfo = instruction.target.typeInfo,
                    writability = null,
                }, scope, ctx));
            }
            if (instruction.target.pointer is KeyOfPointer keyOfTarget
                && instruction.target.typeInfo.type is MemberKind.List or MemberKind.Set or MemberKind.Lookup or MemberKind.Dictionary)
            {
                object? receiver;
                if (client.PendingScriptWrites is { HasCollections: true } && WritesStorage(instruction.target))
                {
                    // Evaluating the key can commit the held batch, so the pending
                    // collection belongs to the one held now.
                    if (NSGetterEvaluator.FindPendingTarget(keyOfTarget, scope, ctx, out receiver, out var pendingEntry, out object? entry) is { } pending)
                        return CollectionMutation.Target(PendingTarget(client, client.PendingScriptWrites!, pending, instruction.target.typeInfo));
                    // An entry of a pending collection: its store is the
                    // collection's, and reading the collection would commit it.
                    if (pendingEntry is { } owner)
                        return CollectionMutation.Target(ResolveCollectionTarget(client, new WriteTarget
                        {
                            pointer = keyOfTarget,
                            typeInfo = instruction.target.typeInfo,
                            writability = owner.Ownership == NeoValueOwnership.Save ? WritabilityKind.Save : WritabilityKind.Session,
                        }, scope, ctx, evaluatedTarget: entry, targetEvaluated: true, pendingEntry: owner));
                    // The key's own code replaced the collection the entry was in.
                    if (entry is object?[] or RuntimeSet or IDictionary<string, object?>)
                        return ResolveCollectionValueMutation(client, instruction, scope, ctx, entry);
                }
                else
                {
                    receiver = Eval(keyOfTarget.keyOf.pointer, scope, ctx);
                }
                if (receiver is NeoScriptObject detached)
                {
                    if (detached.attachedId is null
                        && (instruction.target.typeInfo.type is MemberKind.Set or MemberKind.Dictionary
                            || instruction.target.typeInfo.type == MemberKind.List && instruction.mutation == CollectionMutationKind.Add)
                        && WritesSessionTarget(instruction.target.writability)
                        && Eval(keyOfTarget.keyOf.key, scope, ctx) is string key
                        && NSGetterEvaluator.TryFindDetachedSlot(detached.plan, key, keyOfTarget.keyOf, ctx, out int slotIndex))
                    {
                        var slot = detached.plan.slots[slotIndex];
                        if (slot.kind == NeoGeneratedTypesSupport.DetachedSlotKind.HashCollection
                            && NSGetterEvaluator.TryReadDetachedMember(detached, key, ctx, out var collection, keyOfTarget.keyOf))
                            return CollectionMutation.Local(collection);
                        if (slot.kind == NeoGeneratedTypesSupport.DetachedSlotKind.List)
                            return CollectionMutation.DetachedList(detached, slotIndex);
                        // The list belongs to the selected row. Its detached holder needs no row.
                        if (slot.member is LookupMember && NSGetterEvaluator.TryReadDetachedMember(detached, key, ctx, out var reference, keyOfTarget.keyOf))
                            return ResolveCollectionValueMutation(client, instruction, scope, ctx,
                                NSGetterEvaluator.ReadThroughReference(reference, ctx));
                    }
                    receiver = NSGetterEvaluator.ForwardDetached(detached, ctx);
                }
                if (instruction.target.typeInfo is LookupTypeInfo && FindValueId(receiver, ctx) is not null)
                    return CollectionMutation.Target(ResolveCollectionTarget(client, instruction.target, scope, ctx,
                        keyOfReceiver: receiver));
                object? value = NSGetterEvaluator.EvaluateKeyOf(keyOfTarget, receiver, scope, ctx);
                return ResolveCollectionValueMutation(client, instruction, scope, ctx, value, receiver);
            }
            if (instruction.target.pointer is FunctionPointer { function: TupleElementFunction }
                && client.PendingScriptWrites is { HasCollections: true })
            {
                // Evaluating the tuple can commit the held batch, as a key can.
                if (NSGetterEvaluator.FindPendingTarget(instruction.target.pointer, scope, ctx, out _, out _, out object? element) is { } pending)
                    return CollectionMutation.Target(PendingTarget(client, client.PendingScriptWrites!, pending, instruction.target.typeInfo));
                return ResolveCollectionValueMutation(client, instruction, scope, ctx, element);
            }
            if (instruction.target.pointer is FunctionPointer or ForceUnwrapPointer)
                return ResolveCollectionValueMutation(client, instruction, scope, ctx,
                    Eval(instruction.target.pointer, scope, ctx));
            if (instruction.target.pointer is ReferencePointer or StaticMemberPointer
                && client.PendingScriptWrites is { HasCollections: true } rootBatch
                && NSGetterEvaluator.FindPendingTarget(instruction.target.pointer, scope, ctx, out _, out _, out _) is { } root)
                return CollectionMutation.Target(PendingTarget(client, rootBatch, root, instruction.target.typeInfo));
            if (instruction.target.pointer is StaticMemberPointer staticMember
                && NeoGeneratedTypesSupport.StaticBinding(client, staticMember.memberId,
                    TargetOwnership(client, instruction.target, scope, ctx)).ValueId is null)
                return CollectionMutation.UnboundStatic();
            if (instruction.target.pointer is CallGetterPointer)
            {
                // A getter can return a new collection, or a slot before its owner has any rows.
                object? value = Eval(instruction.target.pointer, scope, ctx);
                if (value is not null && FindValueId(value, ctx) is null)
                    return ResolveCollectionValueMutation(client, instruction, scope, ctx, value);
                return CollectionMutation.Target(ResolveCollectionTarget(client, instruction.target, scope, ctx,
                    evaluatedTarget: value, targetEvaluated: true));
            }
            return CollectionMutation.Target(ResolveCollectionTarget(client, instruction.target, scope, ctx));
        }

        internal static void ApplyCollectionBuiltin(
            object? collection,
            WriteTarget target,
            string mutation,
            object?[] args,
            bool reference,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            object? receiver)
        {
            var instruction = new CollectionCallInstruction
            {
                target = target,
                mutation = mutation,
                reference = reference,
                args = Array.Empty<Pointer>(),
            };
            var resolved = target.pointer is StaticMemberPointer
                ? ResolveCollectionMutation(ctx.client, instruction, scope, ctx)
                : ResolveCollectionValueMutation(ctx.client, instruction, scope, ctx, collection, receiver);
            resolved.Apply(ctx.client, instruction, scope, ctx, args);
        }

        private static CollectionMutation ResolveCollectionValueMutation(
            NeoClient client,
            CollectionCallInstruction instruction,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            object? value,
            object? receiver = null)
        {
            if (value is not null && NeoGeneratedTypesSupport.TryGetDetachedCollectionOrigin(value, out var origin))
            {
                NeoScriptObject owner = origin!.owner;
                if (owner.attachedId is null && owner.plan.slots[origin.index].kind == NeoGeneratedTypesSupport.DetachedSlotKind.HashCollection)
                    return CollectionMutation.Local(value);
                if (owner.attachedId is null
                    && instruction.mutation == CollectionMutationKind.Add
                    && WritesSessionTarget(instruction.target.writability))
                    return CollectionMutation.DetachedList(owner, origin.index);
                return CollectionMutation.Target(ResolveDetachedCollectionTarget(
                    client, owner, origin.index, instruction.target.typeInfo, ctx));
            }
            // A set or map its field let go of no longer resolves through the field's owner.
            if (FindValueId(receiver, ctx) is null || NSGetterEvaluator.IsDetachedCollectionAlias(value))
            {
                if (FindValueId(value, ctx) is not string valueId)
                    return CollectionMutation.Local(value);
                // A local container can hold a stored collection. Its selected
                // row owns the mutation; the container has no storage owner.
                return CollectionMutation.Target(ResolveCollectionTarget(client, new WriteTarget
                {
                    pointer = new ReferencePointer { type = PointerKind.Reference, valueId = valueId },
                    typeInfo = instruction.target.typeInfo,
                    writability = null,
                }, scope, ctx, evaluatedTarget: value, targetEvaluated: true));
            }
            // Sparse fields resolve through their receiver even before their
            // collection payload has acquired a reverse row mapping.
            return CollectionMutation.Target(ResolveCollectionTarget(client, instruction.target, scope, ctx,
                evaluatedTarget: value, targetEvaluated: true, keyOfReceiver: receiver));
        }

        private const string ListIdAssignmentError =
            "Assignment through a List value-id index is read-only; mutate the returned entry or use a positional index.";

        private static bool WritesStorage(WriteTarget target) =>
            target.writability is WritabilityKind.Save or WritabilityKind.Session or WritabilityKind.Runtime or WritabilityKind.Local;

        /// <summary>
        /// The target that mutates <paramref name="pending"/>. A list an
        /// index write made pending has none yet, nor does a collection that
        /// moved stores with its owner.
        /// </summary>
        private static NeoResolvedCollectionTarget PendingTarget(
            NeoClient client,
            NeoWriteBatch batch,
            NeoWriteBatch.PendingCollection pending,
            TypeInfo collectionType)
        {
            if (pending.Target is NeoResolvedCollectionTarget target)
                return target;
            string id = pending.Row.id;
            if (pending is NeoWriteBatch.PendingList)
                batch.ResolveMembers(pending);
            bool isSet = pending.CollectionMember is SetMember;
            if (collectionType is LookupTypeInfo lookup && !isSet)
                target = new NeoLookupSetWriteTarget(id, lookup, pending.Ownership);
            else if (pending is NeoWriteBatch.PendingList)
                target = new NeoListWriteTarget(id, EntryTypeInfo(collectionType), pending.EntryMember, pending.Ownership, isSet: isSet) { Declaration = pending.CollectionMember };
            else
                return PendingDictionaryTarget(pending, EntryTypeInfo(collectionType));
            pending.Target = target;
            return target;
        }

        // A move leaves a pending collection no target in its new store.
        private static NeoDictionaryWriteTarget PendingDictionaryTarget(NeoWriteBatch.PendingCollection pending, TypeInfo entryType)
        {
            if (pending.Target is NeoDictionaryWriteTarget existing)
                return existing;
            var target = new NeoDictionaryWriteTarget(pending.Row.id, entryType, pending.EntryMember, pending.Ownership) { Declaration = pending.CollectionMember };
            pending.Target ??= target;
            return target;
        }

        private static NeoResolvedCollectionTarget ResolveDetachedCollectionTarget(
            NeoClient client,
            NeoScriptObject owner,
            int slotIndex,
            TypeInfo collectionType,
            NSGetterEvaluator.Context ctx)
        {
            NSGetterEvaluator.ForwardDetached(owner, ctx);
            string ownerId = owner.attachedId!;
            var slot = owner.plan.slots[slotIndex];
            var collectionId = CollectionFieldId(client, ownerId, slot.schemaKey);
            if (collectionId is null)
                throw new NSGetterRuntimeError($"Detached collection member '{slot.schemaKey}' was not materialized.");
            NeoValueOwnership ownership = client.TryGetValueOwnership(collectionId, out var resolved)
                ? resolved : NeoValueOwnership.Session;
            EnsureWritableRow(client, collectionId, ownership);
            client.TryGetValue(ownership, collectionId, out MemberValue? row);
            var entry = client.TryResolveCollectionEntryMember(slot.member, row);
            return slot.member is DictionaryMember
                ? new NeoDictionaryWriteTarget(collectionId, EntryTypeInfo(collectionType), entry, ownership) { Declaration = slot.member }
                : new NeoListWriteTarget(collectionId, EntryTypeInfo(collectionType), entry, ownership, isSet: slot.member is SetMember) { Declaration = slot.member };
        }

        // Its own method: the write's closure captures the call's state, and
        // C# allocates a closure where the captured variables are declared.
        private static bool TryMutateUnboundStatic(
            NeoClient client,
            CollectionCallInstruction instruction,
            StaticMemberPointer staticMember,
            object?[] args,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx)
        {
            var binding = NSGetterEvaluator.ResolveStaticBinding(staticMember.memberId, staticMember.staticConstruction, ctx);
            if (binding.ValueId is not null)
                return false;
            PrepareWrite(client, plan =>
            {
                object initialValue = instruction.target.typeInfo.type == MemberKind.Dictionary
                    ? new Dictionary<string, string>() : Array.Empty<string>();
                binding.PreparePayload(plan, initialValue);
                ResolveCollectionTarget(client, instruction.target, scope, ctx, plan)
                    .Mutate(client, instruction.mutation, args, instruction.reference, ctx);
            });
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static object? Eval(
            Pointer pointer,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx)
        {
            return NSGetterEvaluator.EvaluatePointer(pointer, scope, ctx);
        }

        internal static object? EvaluateImmediateObjectInitializer(
            ObjectInitializerPointer pointer,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx) =>
            EvalObjectInitializer(pointer, scope, ctx, ExpressionResumeState.Immediate,
                NeoScriptExecutionOptions.ForImmediate(ctx.client));

        private static object? EvalObjectInitializer(
            ObjectInitializerPointer pointer,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            ExpressionResumeState expressionState,
            NeoScriptExecutionOptions? options)
        {
            string resumeKey = expressionState.Recording
                ? expressionState.NextInvocationKey("initializer:" + pointer.receiver.id)
                : pointer.receiver.id;
            if (expressionState.TryGet(resumeKey, out object? cached, out Exception? error))
            {
                if (error is not null)
                    throw error;
                return cached;
            }
            try
            {
                if (!expressionState.Recording && !ctx.IsEvaluatingInitializer
                    && !ctx.client.IsReplayingVirtualInstance && !ctx.client.IsPreparingVariant
                    && NeoGeneratedTypesSupport.ConstructorForInitializer(pointer, scope, ctx) is { } constructor)
                    return NeoGeneratedTypesSupport.InitializeSimple(constructor, scope, ctx);

                // Execute as inline instructions, with no callable return validation.
                // A suspended child retains its receiver and completed assignments.
                var instructions = pointer.instructions ??= InitializerInstructions(pointer);
                NeoScriptExecutionResult result = ExecuteInstructions(ctx.client, instructions,
                    pointer.receiver.typeInfo, scope.CreateBlock(), ctx, 0, null, options);
                if (result.IsPaused)
                    throw new NeoFunctionCallSuspended(resumeKey, result.SuspendedMemberId!, result);
                expressionState.StoreValue(resumeKey, result.ReturnValue);
                return result.ReturnValue;
            }
            catch (NeoFunctionCallSuspended) { throw; }
            catch (Exception exception)
            {
                expressionState.StoreError(resumeKey, exception);
                throw;
            }
        }

        private static Instruction[] InitializerInstructions(ObjectInitializerPointer pointer)
        {
            var instructions = new Instruction[pointer.assignments.Length + 2];
            instructions[0] = new VariableInstruction { variable = pointer.receiver };
            Array.Copy(pointer.assignments, 0, instructions, 1, pointer.assignments.Length);
            instructions[instructions.Length - 1] = new ReturnInstruction
            {
                pointer = new VariablePointer { variableId = pointer.receiver.id },
            };
            return instructions;
        }

        // A synchronous builtin assigns directly into its caller. Only a
        // receiver, a tuple projection or a materializing root needs a frame.
        internal static NeoOutReference? PrepareImmediateOut(OutPointer pointer, NeoScriptScope caller,
            NSGetterEvaluator.Context ctx, out WriteTarget? local)
        {
            local = null;
            if (pointer.target is not { pointer: VariablePointer variable } target
                || pointer.tuplePath != null || caller.MaterializesRoot || NeoClient.TracksLocalTaint
                || pointer.bindings is { Length: > 0 } bindings
                    && (bindings.Length != 1 || bindings[0].id != variable.variableId))
                return EvaluateOut(pointer, caller, ctx);
            ValidateOut(target);
            if (pointer.bindings is { Length: 1 } declaration)
                BindOut(declaration[0], caller, caller, ctx, ctx);
            local = target;
            return null;
        }

        internal static void AssignImmediateOut(WriteTarget? target, NeoOutReference? reference, object? value,
            NeoScriptScope caller, NSGetterEvaluator.Context ctx)
        {
            if (target == null)
            {
                reference!.Write(value);
                return;
            }
            var variable = (VariablePointer)target.pointer;
            if (NSGetterEvaluator.HasActiveSort(ctx))
                NSGetterEvaluator.AssertNotSorting(Eval(variable, caller, ctx), ctx);
            StoreLocal(target, variable, caller, ctx, value, 0);
        }

        private static void ValidateOut(WriteTarget target)
        {
            if (IsReadOnly(target) || target.writability == WritabilityKind.Setter)
                throw new NSGetterRuntimeError("An out argument must name a writable variable.");
        }

        private static void BindOut(Variable binding, NeoScriptScope source, NeoScriptScope destination,
            NSGetterEvaluator.Context ctx, NSGetterEvaluator.Context frame)
        {
            object? value = NSGetterEvaluator.EvaluateValue(binding.pointer, source, ctx, out double number);
            CoerceLocalNumeric(ref value, ref number, binding.typeInfo, frame);
            destination.SetEvaluationValue(binding, value, number);
        }

        /// <summary>Captures an out target once and routes writes through ordinary assignment.</summary>
        internal static NeoOutReference EvaluateOut(OutPointer pointer, NeoScriptScope caller, NSGetterEvaluator.Context ctx)
        {
            if (pointer.target is null)
                return NeoOutReference.Discard();
            ValidateOut(pointer.target);
            NeoScriptScope captured = caller.CreateBlock();
            NSGetterEvaluator.Context frame = ctx.CaptureOutFrame();
            foreach (Variable binding in pointer.bindings ?? Array.Empty<Variable>())
            {
                // An out declaration belongs to the caller; only receiver captures are private.
                NeoScriptScope bindingScope = pointer.target.pointer is VariablePointer local && local.variableId == binding.id
                    ? caller : captured;
                BindOut(binding, captured, bindingScope, ctx, frame);
            }
            // This private binding cannot collide with a caller's local or a captured receiver.
            NeoScriptScope writeScope = captured.CreateBlock();
            const string assignedId = "$out_value";
            var assignment = new AssignInstruction
            {
                target = pointer.target,
                operatorValue = "=",
                pointer = new VariablePointer { type = PointerKind.Variable, variableId = assignedId },
            };
            return new NeoOutReference(
                () =>
                {
                    object? value = Eval(pointer.target.pointer, captured, frame);
                    foreach (int index in pointer.tuplePath ?? Array.Empty<int>())
                        value = OutTupleAt(value, index)[index];
                    return value;
                },
                value =>
                {
                    if (pointer.tuplePath is { } path)
                        value = ReplaceOutTuple(Eval(pointer.target.pointer, captured, frame), path, 0, value);
                    writeScope.SetLocal(assignedId, value);
                    ExecuteAssign(frame.client, assignment, writeScope, frame, NeoScriptExecutionOptions.ForImmediate(frame.client));
                });
        }

        private static RuntimeTuple OutTupleAt(object? value, int index)
        {
            if (value is not RuntimeTuple tuple || index < 0 || index >= tuple.Count)
                throw new NSGetterRuntimeError("Out tuple target has an invalid element path.");
            return tuple;
        }

        private static object? ReplaceOutTuple(object? value, int[] path, int depth, object? assigned)
        {
            if (depth == path.Length)
                return assigned;
            int index = path[depth];
            RuntimeTuple tuple = OutTupleAt(value, index);
            var elements = new object?[tuple.Count];
            for (int i = 0; i < elements.Length; i++)
                elements[i] = tuple[i];
            elements[index] = ReplaceOutTuple(elements[index], path, depth + 1, assigned);
            return new RuntimeTuple(elements, tuple.TypeInfo);
        }

        internal static object? EvaluateImmediateIncrement(
            IncrementPointer pointer,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx) =>
            EvalIncrement(pointer, scope, ctx, ExpressionResumeState.Immediate,
                NeoScriptExecutionOptions.ForImmediate(ctx.client));

        /// <summary>
        /// P127 §4.4. Runs the increment's assignment in the current scope,
        /// so a local operand is written in place, then reads its result.
        /// </summary>
        private static object? EvalIncrement(
            IncrementPointer pointer,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            ExpressionResumeState expressionState,
            NeoScriptExecutionOptions? options)
        {
            string resumeKey = expressionState.NextInvocationKey("increment");
            if (expressionState.TryGet(resumeKey, out object? cached, out Exception? error))
            {
                if (error is not null)
                    throw error;
                return cached;
            }
            try
            {
                pointer.instructions ??= new Instruction[]
                {
                    pointer.assign,
                    new ReturnInstruction { pointer = pointer.result },
                };
                NeoScriptExecutionResult result = ExecuteInstructions(ctx.client, pointer.instructions,
                    pointer.resultType ??= IncrementResultType(pointer), scope, ctx, 0, null, options);
                if (result.IsPaused)
                    throw new NeoFunctionCallSuspended(resumeKey, result.SuspendedMemberId!, result);
                expressionState.StoreValue(resumeKey, result.ReturnValue);
                return result.ReturnValue;
            }
            catch (NeoFunctionCallSuspended) { throw; }
            catch (Exception exception)
            {
                expressionState.StoreError(resumeKey, exception);
                throw;
            }
        }

        /// <summary>The type of the assignment binding an increment's result reads (§4.4).</summary>
        private static TypeInfo IncrementResultType(IncrementPointer pointer)
        {
            if (pointer.result is not VariablePointer result)
                throw new NSGetterRuntimeError("An increment's result must read a variable.");
            foreach (Variable binding in pointer.assign.bindings ?? Array.Empty<Variable>())
            {
                if (binding.id == result.variableId)
                    return binding.typeInfo;
            }
            throw new NSGetterRuntimeError($"An increment's result reads '{result.variableId}', which its assignment doesn't bind.");
        }

        /// <summary>
        /// Starts a deferred native Function and returns its inline result,
        /// or suspends the frame. Kept out of <see cref="EvalFunctionCall"/>
        /// so the completion closures are only allocated on this path.
        /// </summary>
        private static object? StartDeferredNativeFunction(
            NeoClient client,
            string memberId,
            object? receiver,
            object?[] args,
            TypeInfo[]? typeArguments,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options,
            string resumeKey)
        {
            var suspension = new DeferredNativeFunctionSuspension(client);
            // The caller passes its own copy of the arguments.
            bool owned = true;
            args = NSGetterEvaluator.ResolveHostArguments(args, ctx, ref owned);
            var deferredHandle = client.StartDeferredNativeFunction(
                memberId,
                receiver,
                args,
                typeArguments,
                suspension.Complete,
                suspension.Fail,
                suspension.MarkInvokerReturned,
                options?.CancelContinuationOnDeferredDisposal == true
                    ? suspension.Cancel
                    : suspension.Abandon);
            if (suspension.TryGetInlineResult(
                    out object? inlineValue,
                    out Exception? inlineError))
            {
                if (inlineError is not null)
                    throw inlineError;
                return inlineValue;
            }
            throw new NeoFunctionCallSuspended(
                resumeKey,
                memberId,
                NeoScriptExecutionResult.Paused(
                    memberId,
                    deferredHandle,
                    suspension,
                    inlineValue => NeoScriptExecutionResult.Completed(
                        returned: true,
                        inlineValue)));
        }

        private static object? EvalFunctionCall(
            NeoClient client,
            CallFunctionPointer pointer,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            ExpressionResumeState expressionState,
            NeoScriptExecutionOptions? options)
        {
            string callSiteKey = CallSiteKey(pointer);
            if (!expressionState.Recording)
                return CallFunction(client, pointer, scope, ctx, options, callSiteKey);
            string resumeKey = expressionState.NextInvocationKey(callSiteKey);
            bool hasCached = expressionState.TryGet(resumeKey, out object? cachedValue, out Exception? cachedError);
            if (hasCached)
            {
                if (cachedError is not null)
                    throw cachedError;
                return cachedValue;
            }
            try
            {
                object? value = CallFunction(client, pointer, scope, ctx, options, resumeKey);
                expressionState.StoreValue(resumeKey, value);
                return value;
            }
            catch (NeoFunctionCallSuspended)
            {
                throw;
            }
            catch (Exception exception)
            {
                expressionState.StoreError(resumeKey, exception);
                throw;
            }
        }

        private static string CallSiteKey(CallFunctionPointer pointer)
        {
            if (string.IsNullOrEmpty(pointer.callSiteId))
            {
                throw new NSGetterRuntimeError(
                    "Function call is missing its required callSiteId.");
            }
            return pointer.callSiteId;
        }

        /// <summary>
        /// One call through a call site. A frame that records results for a
        /// resume wraps it; an immediate frame, which has nothing to record,
        /// calls it directly.
        /// </summary>
        private static object? CallFunction(
            NeoClient client,
            CallFunctionPointer pointer,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options,
            string resumeKey)
        {
            if (pointer.resolvedTargets is { nativeFunction: { intrinsic: true, signature: { argumentTypes.Length: 0, Dispatch: not NeoFunctionDispatchKind.Asynchronous } } direct } area
                && ReferenceEquals(area.schemaResolution, client.SchemaResolution) && pointer.args.Length == 0
                && NeoScriptGridQueries.IsAreaQuery(area.memberId) && pointer.receiver.IsInstance
                && pointer.receiver.pointer is VariablePointer source && pointer.interfaceMember == null
                && client.ReadsWithoutCapture && !client.HoldsScriptAliases && ctx.expressionHandlers is ImmediateHandlers
                && scope.TryReadSlotValue(source, out var self) && self is INeoValueReference { valueId: { } origin }
                && NSGetterEvaluator.MatchesCallReceiver(self, ctx, area.receiverClassId))
                return client.ScriptGridQueries.Area(origin, NSGetterEvaluator.NativeTypeArguments(direct, pointer, ctx), ctx);
            if (pointer.receiver.pointer is FunctionPointer { function: WorldLayerFunction { info.source: "grid" } world }
                && pointer.resolvedTargets is { nativeFunction: { layerMethod: { tile: false, link: false, operation: "TrySpawn" }, signature: { Dispatch: not NeoFunctionDispatchKind.Asynchronous, argumentTypes.Length: 2, genericParams: null } } } cached
                && ReferenceEquals(cached.schemaResolution, client.SchemaResolution)
                && cached.receiverClassId == world.info.layerClassId && pointer.args.Length == 2 && pointer.interfaceMember == null
                && ctx.expressionHandlers is ImmediateHandlers)
            {
                var info = world.info;
                var grid = NSGetterEvaluator.EvaluatePointer(info.receiverPointer, scope, ctx);
                var layer = NeoWorldLayerRuntime.ResolveLayer(grid, info.layerClassId, info.source, ctx);
                var position = NSGetterEvaluator.EvaluatePointer(pointer.args[0], scope, ctx);
                var local = NSGetterEvaluator.EvaluatePointer(pointer.args[1], scope, ctx);
                return NeoWorldLayerRuntime.Spawn(layer, position, local, ctx, scope, pointer);
            }
            var receiver = NSGetterEvaluator.EvalCallReceiver(
                pointer.receiver,
                scope,
                ctx);
            if (pointer.optional == true && receiver is null)
            {
                if (!pointer.receiver.IsStatic)
                {
                    return null;
                }
            }
            if (pointer.receiver.IsStatic && NSGetterEvaluator.TryStaticRandom(pointer, scope, ctx, out var number))
                return NSGetterEvaluator.Box(number);
            if (NSGetterEvaluator.TrySpecialCall(pointer, receiver, scope, ctx, out var answer, out var implementation))
                return answer;
            NSGetterEvaluator.CallSiteTarget? target = NSGetterEvaluator.ResolveCallTarget(
                pointer,
                receiver,
                ctx,
                implementation: implementation);
            if (target?.nativeFunction is
                {
                    layerMethod: { tile: false, link: false, operation: "Remove" },
                    signature: { argumentTypes.Length: 1, genericParams: null, Dispatch: not NeoFunctionDispatchKind.Asynchronous }
                }
                && pointer.args.Length == 1 && pointer.interfaceMember == null && ctx.expressionHandlers is ImmediateHandlers
                && pointer.args[0] is VariablePointer v && scope.TryReadOwnValue(v, out var item)
                && NSGetterEvaluator.MatchesCallReceiver(item, ctx, null) && !client.HoldsScriptAliases)
            {
                return NSGetterEvaluator.Box(new NeoLayerQuery(client, receiver, false, false, ctx).ContainsId(((INeoValueReference)item!).valueId, true));
            }
            if (target is { nativeFunction: { intrinsic: true, signature: { argumentTypes.Length: 0, Dispatch: not NeoFunctionDispatchKind.Asynchronous } } native }
                && pointer.args.Length == 0 && NeoScriptGridQueries.IsAreaQuery(target.memberId)
                && receiver is INeoValueReference { valueId: { } rowId } && ctx.client.ReadsWithoutCapture && !ctx.client.HoldsScriptAliases)
                return client.ScriptGridQueries.Area(rowId, NSGetterEvaluator.NativeTypeArguments(native, pointer, ctx), ctx);
            if (target?.function is { } resolved)
            {
                // A parameterless class implementation needs only the resolved
                // receiver. Keep interface defaults and argument binding on the full path.
                if (options is { AllowDeferredFunctionCalls: false, immediateHandlers: not null } && resolved.CanRunInline &&
                    ReferenceEquals(ctx.expressionHandlers, options.immediateHandlers) && pointer.receiver.staticConstruction == null &&
                    pointer.interfaceConstruction == null && pointer.staticConstruction == null &&
                    (pointer.interfaceMember == null || resolved.ArgumentTypes.Length == 0
                        && implementation is { StaticConstruction: null, InterfaceConstruction: null }) &&
                    (receiver != null || resolved.IsStatic) && ctx.staticConstruction == null && ctx.interfaceConstruction == null &&
                    ReferenceEquals(client.ActiveScriptContext, ctx) && ctx.allocationTracker.ActiveExecutionCount != 0)
                    return NeoNSFunctionRuntime.RunInner(client, resolved, receiver, scope, ctx, options, pointer);
                return InvokeFrame(client, pointer, scope, ctx, options, resumeKey, receiver, target, resolved, implementation);
            }
            return InvokeNative(client, pointer, scope, ctx, options, resumeKey, receiver, target);
        }

        private static object? InvokeFrame(NeoClient client, CallFunctionPointer pointer, NeoScriptScope scope,
            NSGetterEvaluator.Context ctx, NeoScriptExecutionOptions? options, string resumeKey, object? receiver,
            NSGetterEvaluator.CallSiteTarget target, NeoResolvedNSFunction resolved, NeoInterfaceDispatch.Implementation? implementation)
        {
            bool deferred = resolved.Deferred;
            if (deferred && options?.AllowDeferredFunctionCalls != true)
            {
                throw new NeoDeferredFunctionRuntimeError(
                    $"NSFunction '{resolved.Member.name}' ({target.memberId}) deferred-mode mismatch: " +
                    "an immediate NeoScript frame called its deferred signature; " +
                    "compiled call IR is stale/corrupt.");
            }
            NeoScriptExecutionResult nested = NeoNSFunctionRuntime.ExecuteResolved(
                client,
                resolved,
                receiver,
                Array.Empty<object?>(),
                ctx,
                options ?? NeoScriptExecutionOptions.ForImmediate(client),
                site: pointer,
                siteScope: scope,
                interfaceImplementation: implementation);
            if (nested.IsPaused)
            {
                if (!deferred)
                {
                    nested.Deferred?.DisposeFromOwner(
                        "non-deferred NSFunction suspended");
                    throw new NSGetterRuntimeError(
                        $"Non-deferred NSFunction '{resolved.Member.name}' suspended; its compiled IR is stale or corrupt.");
                }
                throw new NeoFunctionCallSuspended(
                    resumeKey,
                    target.memberId,
                    nested);
            }
            return nested.ReturnValue;
        }

        private static object? InvokeNative(NeoClient client, CallFunctionPointer pointer, NeoScriptScope scope,
            NSGetterEvaluator.Context ctx, NeoScriptExecutionOptions? options, string resumeKey,
            object? receiver, NSGetterEvaluator.CallSiteTarget? target)
        {
            object?[] args = NSGetterEvaluator.RentArguments(pointer);
            try
            {
                NSGetterEvaluator.EvaluateArguments(pointer, args, scope, ctx, target);
                if (target is null)
                {
                    object? fallback = NSGetterEvaluator.EvaluateMissingMemberFallback(
                        pointer,
                        receiver,
                        args,
                        ctx);
                    return fallback;
                }
                string memberId = target.memberId;
                NeoClient.ResolvedNativeFunction? nativeFunction = target.nativeFunction;
                FunctionMember? native = nativeFunction?.signature;
                if (native?.Dispatch != NeoFunctionDispatchKind.Asynchronous)
                {
                    // P65 §2.5 — filled BEFORE dispatch so the native
                    // exact-arity check stands. Deferred functions reject
                    // defaulted parameters (§1.4), so the branch below
                    // stays unfilled.
                    return NSGetterEvaluator.InvokeNativeFunction(
                        memberId, nativeFunction, receiver,
                        NSGetterEvaluator.FillNativeCallSiteArguments(client, memberId, native, args, pointer), ctx,
                        site: pointer, ownsArguments: true, caller: scope);
                }
                else
                {
                    if (options?.AllowDeferredFunctionCalls != true)
                    {
                        string functionName = client.TryGetMember(
                            memberId, out JsonMember? deferredMember)
                                ? deferredMember.name
                                : memberId;
                        throw new NeoDeferredFunctionRuntimeError(
                            $"Function '{functionName}' ({memberId}) deferred-mode mismatch: " +
                            "an immediate NeoScript frame called its deferred signature; " +
                            "compiled call IR is stale/corrupt.");
                    }
                    TypeInfo[]? typeArguments = native?.genericParams is null
                        ? null
                        : NSGetterEvaluator.NativeTypeArguments(nativeFunction!, pointer, ctx);
                    return StartDeferredNativeFunction(
                        client, memberId, receiver, args.AsSpan().ToArray(), typeArguments, ctx, options, resumeKey);
                }
            }
            finally
            {
                NSGetterEvaluator.ReturnArguments(pointer, args);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool EvaluateBoolean(
            BooleanExpression expression,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx)
        {
            return NSGetterEvaluator.EvalStatementCondition(expression, scope, ctx);
        }

        internal static NeoScriptExecutionResult ExecuteSetterAssignment(
            NeoClient client,
            AssignInstruction instruction,
            object? rhs,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options)
        {
            if (instruction.target.pointer is not CallGetterPointer callGetter)
            {
                throw new NSGetterRuntimeError(
                    "Setter write target must be a callGetter pointer.");
            }
            object? receiver = NSGetterEvaluator.EvalCallReceiver(
                callGetter.receiver,
                scope,
                ctx);
            return ExecuteSetterWrite(client, callGetter, receiver, instruction.target.typeInfo, rhs, ctx, options);
        }

        /// <summary>A setter write through <paramref name="callGetter"/> on its evaluated receiver.</summary>
        internal static NeoScriptExecutionResult ExecuteSetterWrite(
            NeoClient client,
            CallGetterPointer callGetter,
            object? receiver,
            TypeInfo typeInfo,
            object? rhs,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions? options)
        {
            bool isStatic = callGetter.receiver.IsStatic;
            string effectiveMemberId = NSGetterEvaluator.ResolveSetterMember(
                callGetter,
                isStatic ? null : receiver,
                ctx,
                out JsonMember? effectiveMember);
            TypeInfo[]? extensionTypeArguments = null;
            if (effectiveMember is NSPropertyMember { extension: not null } extension)
            {
                if (isStatic != (extension.Modifier == NeoMemberModifierKind.Static))
                    throw new NSGetterRuntimeError($"Extension setter '{extension.name}' has the wrong receiver mode.");
                if (!isStatic && receiver is null && extension.extension.receiverType.required)
                    throw new NSGetterRuntimeError("Cannot invoke an extension setter on a null receiver.", NeoErrorContract.NeoNullReferenceError);
                extensionTypeArguments = NeoExtensionRuntime.BindProperty(extension, callGetter.typeArguments, receiver, ctx);
            }
            else if (!isStatic && receiver is null)
            {
                throw new NSGetterRuntimeError("Cannot invoke setter on a null receiver.", NeoErrorContract.NeoNullReferenceError);
            }
            if (isStatic
                && (effectiveMember is null
                    || effectiveMember.Modifier != NeoMemberModifierKind.Static
                    || callGetter.receiver.memberId != effectiveMemberId))
            {
                throw new NSGetterRuntimeError(
                    $"Static setter target '{effectiveMemberId}' is missing, not static, or does not match its receiver.");
            }
            if (NSGetterEvaluator.ContainsFrame(ctx.setterCallStack, effectiveMemberId))
            {
                throw new NSGetterRuntimeError(
                    $"Circular setter call: '{effectiveMember?.name ?? effectiveMemberId}'.");
            }

            if (effectiveMember is not NSPropertyMember && effectiveMember is not null && receiver is not null)
            {
                string schemaKey = client.FindSchemaPlacement(effectiveMemberId)!.schemaKey;
                if (receiver is NeoScriptObject { attachedId: null } detached
                    && NSGetterEvaluator.TryWriteDetachedMember(detached, schemaKey, rhs, ctx, null))
                    return default;
                string rowId = NSGetterEvaluator.FindRowIdByReference(receiver, ctx)!;
                WriteConstructedClassMember(client, rowId, schemaKey, effectiveMember,
                    NSGetterEvaluator.FindRowOwnershipByReference(receiver, ctx) ?? ctx.valueOwnership, rhs, ctx);
                return default;
            }
            FunctionWithReturnType? setter = (effectiveMember as NSPropertyMember)?.setter;
            if (setter is null)
            {
                string missingName = effectiveMember?.name ?? effectiveMemberId;
                throw new NSGetterRuntimeError(
                    $"NeoScript property '{missingName}' has no compiled setter — save its code to compile it.");
            }

            // The compiler lowers compound/increment assignment into the
            // fully operator-applied expression stored in `pointer` (which
            // includes the callGetter read). `operatorValue` is descriptive
            // metadata here, exactly as it is for storage-backed writes; do
            // not apply the operator a second time.
            object? value = CoerceSetterValue(rhs, typeInfo, ctx);

            var staticType = (callGetter.receiver.staticConstruction ?? callGetter.staticConstruction) is not { } construction ? null
                : NSGetterEvaluator.RuntimeTypeOf(NSGetterEvaluator.CloseContextType(construction, ctx));
            if (staticType is not null)
                client.EnsureStaticConstruction(staticType);
            var nestedOptions = options is null || ctx.constructorBody
                ? NeoScriptExecutionOptions.ForUnityProperty(client, effectiveMemberId)
                : options.ForProperty(effectiveMemberId);
            return ExecuteNestedSetter(ctx, nestedOptions, effectiveMemberId, setter, isStatic ? null : receiver, value,
                staticType, null, extensionTypeArguments);
        }

        // Only a continuation needs to keep its own context after the caller
        // resumes. Synchronous setters use the same frames as functions.
        internal static NeoScriptExecutionResult ExecuteNestedSetter(
            NSGetterEvaluator.Context ctx, NeoScriptExecutionOptions options, string memberId,
            FunctionWithReturnType setter, object? receiver, object? value,
            TypeBinding? staticType, TypeBinding? interfaceType, TypeInfo[]? typeArguments = null)
        {
            bool separate = options.AllowDeferredFunctionCalls || ctx.initializerClosureOwner != null;
            int frame = separate ? -1 : ctx.EnterSetter(memberId, receiver);
            try
            {
                var nested = separate ? ctx.WithSetterPushed(memberId, receiver) : ctx;
                nested.staticConstruction = staticType;
                nested.interfaceConstruction = interfaceType;
                if (typeArguments != null)
                    nested.BindFunctionTypeArguments(typeArguments);
                PrepareFunctionContext(nested, options, frame);
                return ExecuteSetter(ctx.client, setter, value, nested, options);
            }
            finally
            {
                if (!separate)
                    ctx.ExitFunction(frame);
            }
        }

        /// <summary>
        /// Runs a compiled setter in its body's pooled scope, binding the
        /// <c>[__this__, __root__, __value__]</c> parameters by slot. The
        /// receiver and root are <paramref name="ctx"/>'s.
        /// </summary>
        internal static NeoScriptExecutionResult ExecuteSetter(
            NeoClient client,
            FunctionWithReturnType setter,
            object? value,
            NSGetterEvaluator.Context ctx,
            NeoScriptExecutionOptions options)
        {
            NeoScriptScopeLayout layout = setter.scopeLayout ??= new NeoScriptScopeLayout(setter);
            NeoScriptScope scope = layout.RentScope();
            bool completed = false;
            try
            {
                if (layout.thisSlot >= 0)
                    scope.SetParameter(layout.thisSlot, ctx.thisValue);
                else
                    scope["__this__"] = ctx.thisValue;
                if (layout.rootSlot >= 0)
                    scope.SetParameter(layout.rootSlot, ctx.rootValue);
                else
                    scope["__root__"] = ctx.rootValue;
                if (layout.valueSlot >= 0)
                    scope.SetParameter(layout.valueSlot, value);
                else
                    scope[NeoScriptScopeLayout.ValueParameterId] = value;
                if (layout.contextSlot >= 0)
                    scope.SetParameter(layout.contextSlot, ctx.contextValue);
                else if (ctx.contextValue is not null)
                    scope["__context__"] = ctx.contextValue;
                NeoScriptExecutionResult result = Execute(
                    client,
                    setter,
                    scope,
                    ctx,
                    options,
                    (terminal, _) => ValidateStatementTerminal(
                        terminal,
                        "NeoScript property setter"));
                completed = !result.IsPaused;
                return result;
            }
            finally
            {
                // A suspended setter's continuation still holds the scope.
                if (completed)
                    layout.ReturnScope(scope, client);
                else
                    layout.AbandonScope(scope);
            }
        }

        private static object? CoerceSetterValue(object? value, TypeInfo typeInfo, NSGetterEvaluator.Context ctx, bool captureList = true)
        {
            if (typeInfo.type == MemberKind.Decimal
                && value is double or float or int or long or short or decimal)
            {
                return NSGetterEvaluator.CoerceDecimalOperand(value, "setter value");
            }
            return NSGetterEvaluator.CoerceNumericBinding(value, typeInfo, "setter value", ctx, captureList);
        }

        /// <summary>
        /// P43 §6.1 step 4 — writes one schema key of a freshly constructed
        /// class row through the exact target a <c>this.X = …</c> assignment
        /// resolves to. Sharing the target rather than re-implementing the
        /// write is what keeps a call-site initializer's replacement of a
        /// member the body already wrote behaving identically to the body
        /// writing it twice: the displaced child is unlinked, and an attached
        /// class value goes through the ordinary import funnel.
        /// </summary>
        internal static void WriteConstructedClassMember(
            NeoClient client,
            string parentRowId,
            string schemaKey,
            JsonMember member,
            NeoValueOwnership ownership,
            object? value,
            NSGetterEvaluator.Context ctx)
        {
            new NeoClassMemberWriteTarget(parentRowId, schemaKey, member, ownership)
                .Write(client, value, ctx);
        }

        private static NeoResolvedWriteTarget ResolveTarget(
            NeoClient client,
            WriteTarget target,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx)
        {
            switch (target.pointer)
            {
                case StaticMemberPointer staticMember:
                    return new NeoStaticMemberWriteTarget(
                        NSGetterEvaluator.ResolveStaticBinding(staticMember.memberId, staticMember.staticConstruction, ctx),
                        target.typeInfo);
                case ReferencePointer reference:
                    {
                        NeoValueOwnership ownership = TargetOwnership(client, target, scope, ctx);
                        string rowId = EnsureWritableRow(client, reference.valueId, ownership);
                        return new NeoRowWriteTarget(rowId, target.typeInfo, ownership);
                    }
                case KeyOfPointer keyOfPointer:
                    return ResolveKeyOfWriteTarget(
                        client,
                        target,
                        keyOfPointer,
                        Eval(keyOfPointer.keyOf.pointer, scope, ctx),
                        scope,
                        ctx);
                default:
                    throw new NSGetterRuntimeError(
                        $"Unsupported assignment target '{NeoDiagnostic.NameOf(target.pointer)}'.");
            }
        }

        /// <summary>
        /// Resolves a keyed write on a receiver the caller already evaluated.
        /// A detached receiver materializes here, since the write needs rows.
        /// </summary>
        /// <param name="rent">Whether a class member target comes from <see cref="NeoClassMemberWriteTarget.Rent"/>; the caller releases it.</param>
        private static NeoResolvedWriteTarget ResolveKeyOfWriteTarget(
            NeoClient client,
            WriteTarget target,
            KeyOfPointer keyOfPointer,
            object? receiver,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            bool rent = false)
        {
            if (receiver is NeoScriptObject detached)
                receiver = NSGetterEvaluator.ForwardDetached(detached, ctx);
            else
                receiver = NSGetterEvaluator.AttachDetachedCollection(receiver, ctx);
            // A literal key cannot change the receiver. Let the target's single
            // row/member lookup also determine runtime ownership. A computed
            // key still evaluates after its ownership check.
            var keyOf = keyOfPointer.keyOf;
            bool infer = receiver != null && keyOf.key is ValuePointer { primitiveResolved: true, primitive: string }
                && target.writability is null or WritabilityKind.Local or WritabilityKind.Session or WritabilityKind.Runtime;
            NeoValueOwnership? declared = infer ? null : TargetOwnership(client, target, scope, ctx, receiver);
            return ResolveKeyOfTarget(client, keyOf, target, declared, receiver, scope, ctx, rent);
        }

        private static NeoResolvedCollectionTarget ResolveCollectionTarget(
            NeoClient client,
            WriteTarget target,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx, NeoWritePlan? preparedPlan = null,
            object? evaluatedTarget = null,
            bool targetEvaluated = false,
            object? keyOfReceiver = null,
            (NeoValueOwnership Ownership, string? EntryId)? pendingEntry = null)
        {
            NeoValueOwnership ownership = pendingEntry?.Ownership ?? TargetOwnership(client, target, scope, ctx, keyOfReceiver);
            string? rowId;
            JsonMember? member = null;
            if (target.pointer is StaticMemberPointer staticMember)
            {
                var binding = NSGetterEvaluator.ResolveStaticBinding(staticMember.memberId, staticMember.staticConstruction, ctx);
                // A generic type's static holds what its construction binds.
                member = binding.Member;
                rowId = binding.ValueId;
            }
            else if (target.typeInfo is LookupTypeInfo && pendingEntry?.EntryId is { } selectionId)
            {
                // The pending collection has already evaluated the index.
                rowId = selectionId;
            }
            else if (target.typeInfo is LookupTypeInfo && target.pointer is KeyOfPointer lookupKeyOf)
            {
                // A lookup READ resolves to the looked-up entries, so the
                // evaluated value reverse-maps to an ASSET row (the first
                // entry) — mutating that throws "not save-owned" even though
                // the author wrote a perfectly legal save mutation. Lookup
                // mutations target the save-side ref list: read the
                // receiver's raw member id instead of evaluating the lookup.
                object? receiver = keyOfReceiver ?? Eval(lookupKeyOf.keyOf.pointer, scope, ctx);
                if (receiver is object?[] entries)
                {
                    rowId = NSGetterEvaluator.RawListEntry(entries, lookupKeyOf.keyOf.key, scope, ctx) as string;
                }
                else
                {
                    rowId = null;
                    string? receiverRowId = FindValueId(receiver, ctx);
                    object? key = Eval(lookupKeyOf.keyOf.key, scope, ctx);
                    string lookupKey = ToStringKey(key, "Lookup member key");
                    if (receiverRowId is not null)
                        rowId = CollectionFieldId(client, receiverRowId, lookupKey);
                }
            }
            else
            {
                object? value = targetEvaluated ? evaluatedTarget : Eval(target.pointer, scope, ctx);
                member = NSGetterEvaluator.FindRowMemberByReference(value, ctx);
                rowId = FindValueId(value, ctx);
                if (rowId is null && target.pointer is KeyOfPointer collectionKeyOf)
                {
                    // P75: a collection read on a sparse receiver resolves
                    // through the virtual index and hands back a payload no
                    // reverse map has seen. Resolve the target the way the
                    // member-write path does — receiver row id plus schema
                    // key, stored body first, then the deterministic virtual
                    // id the write materializes under.
                    object? receiver = keyOfReceiver ?? Eval(collectionKeyOf.keyOf.pointer, scope, ctx);
                    string? receiverRowId = FindValueId(receiver, ctx);
                    object? key = Eval(collectionKeyOf.keyOf.key, scope, ctx);
                    string schemaKey = ToStringKey(key, "Collection member key");
                    if (receiverRowId is not null)
                        rowId = CollectionFieldId(client, receiverRowId, schemaKey);
                }
            }
            if (rowId == null)
            {
                throw new NSGetterRuntimeError("Collection mutation target is not backed by a Neo value row.");
            }
            return ResolveCollectionRow(client, target.typeInfo, ownership, rowId, member, preparedPlan);
        }

        private static NeoResolvedCollectionTarget ResolveCollectionRow(NeoClient client, TypeInfo typeInfo,
            NeoValueOwnership ownership, string rowId, JsonMember? member, NeoWritePlan? preparedPlan)
        {
            ownership = client.ConstructionOwnership(ownership, rowId);
            if (preparedPlan is null && client.PendingScriptWrites?.Target(ownership, rowId) is NeoResolvedCollectionTarget pending)
                return pending;
            if (member is null && typeInfo.type is MemberKind.List or MemberKind.Set or MemberKind.Lookup)
                client.TryInferMemberForValueId(rowId, out member);
            if (typeInfo is not LookupTypeInfo
                && member is ListMember listMember && client.IsUnorderedList(listMember))
            {
                if (ownership == NeoValueOwnership.Asset
                    || !client.TryGetValueOwnership(rowId, out NeoValueOwnership currentOwnership)
                    || currentOwnership != ownership)
                    throw new NSGetterRuntimeError($"Cannot mutate value '{rowId}' because it is not {ownership.ToString().ToLowerInvariant()}-owned.");
                return new NeoUnorderedListWriteTarget(rowId, listMember, ownership, preparedPlan);
            }
            rowId = EnsureWritableRow(client, rowId, ownership);
            if (!client.TryGetValue(ownership, rowId, out MemberValue? row))
            {
                throw new NSGetterRuntimeError($"Missing collection row '{rowId}'.");
            }
            if (row is ArrayMemberValue)
            {
                // A Set<T> target holds an owned Set or a lookup set: the
                // stored member picks the semantics, not the static type.
                if (typeInfo is LookupTypeInfo lookupTypeInfo && member is not SetMember)
                {
                    return new NeoLookupSetWriteTarget(rowId, lookupTypeInfo, ownership, preparedPlan, member as EnumMember);
                }
                return new NeoListWriteTarget(
                    rowId,
                    EntryTypeInfo(typeInfo),
                    client.TryResolveCollectionEntryMember(member, row),
                    ownership,
                    preparedPlan,
                    member is SetMember)
                {
                    Declaration = member
                };
            }
            if (row is ObjectMemberValue)
            {
                return new NeoDictionaryWriteTarget(rowId, EntryTypeInfo(typeInfo),
                    client.TryResolveCollectionEntryMember(member, row), ownership, preparedPlan)
                {
                    Declaration = member
                };
            }
            throw new NSGetterRuntimeError("Collection mutation target must be a list or dictionary.");
        }

        private static NeoResolvedWriteTarget ResolveKeyOfTarget(
            NeoClient client,
            KeyOf keyOf,
            WriteTarget target,
            NeoValueOwnership? declared,
            object? receiver,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            bool rent)
        {
            TypeInfo targetType = target.typeInfo;
            object? key = Eval(keyOf.key, scope, ctx);
            var heldBy = NSGetterEvaluator.FindRowOwnershipByReference(receiver, ctx, out var receiverRef);
            string? receiverRowId = receiver is INeoValueReference { valueId: { Length: > 0 } id } ? id
                : receiverRef?.valueId is { Length: > 0 } storedId ? storedId : FindValueId(receiver, ctx);
            // The key's own code can assign the receiver's slot another collection.
            if (receiverRowId is null || NSGetterEvaluator.IsReleasedDictionary(receiver))
            {
                object? current = NSGetterEvaluator.RuntimeCollection(receiver, ctx);
                heldBy = NSGetterEvaluator.FindRowOwnershipByReference(current, ctx, out receiverRef);
                // It can also have stored the released collection in a row again.
                if (receiverRef is not null)
                {
                    receiver = current;
                    receiverRowId = receiverRef.valueId;
                }
                else if (current is object?[] or RuntimeDictionary or Dictionary<string, object?>)
                    return new NeoLocalEntryWriteTarget(receiver!, key);
            }
            if (receiverRowId == null)
            {
                throw new NSGetterRuntimeError("Assignment receiver is not backed by a Neo value row.");
            }
            NeoValueOwnership receiverOwnership = heldBy
                ?? (client.TryGetValueOwnership(receiverRowId, out var resolvedOwnership) ? resolvedOwnership
                    : declared ?? throw new NSGetterRuntimeError("Cannot write runtime-owned target because its value ownership could not be resolved."));
            NeoValueOwnership ownership = declared ?? receiverOwnership;
            // The receiver's reference keeps its row's node, so the read
            // skips the id lookup.
            NeoValueNode? receiverNode = null;
            MemberValue? row;
            if (receiverRef is not null
                && receiverRef.valueId == receiverRowId
                && receiverRef.ownership == receiverOwnership)
            {
                row = client.ReadScriptRow(receiverOwnership, receiverRowId, ref receiverRef.node);
                receiverNode = receiverRef.node;
            }
            else
            {
                row = client.ReadScriptRow(receiverOwnership, receiverRowId, ref receiverNode);
            }
            if (row is null)
            {
                throw new NSGetterRuntimeError($"Missing receiver row '{receiverRowId}'.");
            }

            // A value a script took out of a Save slot lives in Session until
            // it's stored again. The read above settled a held move.
            if (receiverOwnership != ownership)
                ownership = client.ConstructionOwnership(ownership, receiverRowId);

            if (row is not ObjectMemberValue { classId.Length: > 0 })
            {
                if (declared == null)
                    RequireWritableOwnership(ownership, target.writability);
                EnsureWritableRow(client, receiverRowId, ownership, receiverNode);
            }

            // P42 §1.2 / §3. A structured leaf is one value row, so a field
            // assignment is a read-modify-write of that row rather than a new
            // storage unit. This arm sits ahead of the collection arms because
            // a sprite receiver unwraps to an `IDictionary` and would
            // otherwise read as a plain dictionary entry write.
            //
            // Everything that governs a whole-value assignment has already
            // happened above and is untouched: `TargetOwnership` rejected an
            // Immutable/read-only target, and `EnsureWritableRow` rejected a
            // row that is not owned by the target store. A field write on an
            // Immutable-resolved member therefore fails identically to a
            // whole-value write on it.
            if (NeoStructuredLeafFieldWriteTarget.IsStructuredLeafRow(row))
            {
                return NeoStructuredLeafFieldWriteTarget.Create(
                    receiverRowId,
                    ToStringKey(key, "Structured leaf field name"),
                    targetType,
                    ownership,
                    rent,
                    rent && ownership == receiverOwnership ? row : null,
                    rent ? receiverNode : null);
            }
            if (row is ArrayMemberValue)
            {
                if (key is string)
                {
                    throw new NSGetterRuntimeError(ListIdAssignmentError);
                }
                return new NeoListIndexWriteTarget(receiverRowId, ToInt(key, "List assignment index"), targetType, ownership);
            }
            if (row is ObjectMemberValue objectRow)
            {
                if (string.IsNullOrEmpty(objectRow.classId))
                {
                    return new NeoDictionaryEntryWriteTarget(receiverRowId, key, targetType,
                        receiverRef?.EntryMember(client), ownership, receiverRef?.CollectionMember(client) as DictionaryMember);
                }
                string keyString = ToStringKey(key, "Dictionary/class assignment key");
                if (NSGetterEvaluator.TryResolveSurfaceMember(
                        keyOf, receiverRef, objectRow.classId!, keyString, ctx, out JsonMember? memberMember, out MergedSchemaEntry? entry))
                {
                    // Collection entries close through the assignment receiver,
                    // which can differ from the calling function's this value.
                    var targetEnv = memberMember is GenericMember or ListMember or DictionaryMember or TupleMember
                        ? NeoNSFunctionRuntime.ResolveReceiverGenericEnv(
                            client, receiver!, ctx, $"Member '{memberMember.name}'")
                        : null;
                    if (memberMember is GenericMember)
                    {
                        memberMember = NeoGenericResolution.SubstituteMember(client, memberMember, targetEnv!);
                    }
                    client.EnsureMemberPartitionLoaded(memberMember!, receiverRowId);
                    string? childValueId = objectRow.StoredFieldId(keyString);
                    NeoValueOwnership fieldOwnership = client.ChildValueOwnership(memberMember, receiverOwnership, childValueId);
                    // Compiled casts from object carry Save even when the held
                    // class lives in Session. The resolved member owns the write.
                    if (declared == null)
                    {
                        RequireWritableOwnership(fieldOwnership, target.writability);
                        ownership = fieldOwnership;
                    }
                    else if (ownership == client.ChildOwnership(memberMember, receiverOwnership)
                        || ownership == NeoValueOwnership.Save && keyOf.pointer is CastPointer cast
                            && cast.sourceType.type == MemberKind.Object && cast.targetType.type == MemberKind.Class)
                        ownership = fieldOwnership;
                    if (fieldOwnership != ownership || fieldOwnership == NeoValueOwnership.Asset)
                        throw new NSGetterRuntimeError($"Member '{memberMember!.name}' is not {ownership}-owned.");
                    NeoValueNode? childNode = NSGetterEvaluator.RememberedChildNode(receiver, entry!);
                    if (rent)
                    {
                        return NeoClassMemberWriteTarget.Rent(
                            receiverRowId,
                            keyString,
                            memberMember!,
                            ownership,
                            receiverOwnership,
                            receiverNode,
                            childNode,
                            targetEnv);
                    }
                    return new NeoClassMemberWriteTarget(
                        receiverRowId,
                        keyString,
                        memberMember!,
                        ownership,
                        receiverOwnership,
                        receiverNode,
                        childNode,
                        targetEnv);
                }
                if (declared == null)
                    RequireWritableOwnership(ownership, target.writability);
                EnsureWritableRow(client, receiverRowId, ownership, receiverNode);
                return new NeoDictionaryEntryWriteTarget(receiverRowId, keyString, targetType,
                    client.TryResolveCollectionEntryMember(receiverRef?.member, row), ownership);
            }
            throw new NSGetterRuntimeError("Assignment receiver must be a list, dictionary, or class object.");
        }

        /// <param name="keyOfReceiver">A keyed target's already-evaluated receiver, when the caller has it.</param>
        private static NeoValueOwnership TargetOwnership(
            NeoClient client,
            WriteTarget target,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            object? keyOfReceiver = null)
        {
            if (target.writability is null)
            {
                if (TryInferTargetOwnership(client, target.pointer, scope, ctx, keyOfReceiver, out NeoValueOwnership inferred))
                {
                    return inferred;
                }
                throw new NSGetterRuntimeError("Cannot mutate read-only dialogue action target.");
            }
            return target.writability switch
            {
                WritabilityKind.Save => NeoValueOwnership.Save,
                WritabilityKind.ImmutableToSaveLookup => NeoValueOwnership.Save,
                // A keyed write lands on the row its receiver holds: a local
                // can hold a Save row, and placement can adopt a constructor
                // local's identity into Save before this assignment.
                WritabilityKind.Session or WritabilityKind.Local when target.pointer is KeyOfPointer => ResolveRuntimeTargetOwnership(
                    client, target.pointer, scope, ctx, keyOfReceiver),
                WritabilityKind.Session => NeoValueOwnership.Session,
                WritabilityKind.ImmutableToSessionLookup => NeoValueOwnership.Session,
                WritabilityKind.Local => NeoValueOwnership.Session,
                WritabilityKind.Runtime => ResolveRuntimeTargetOwnership(
                    client, target.pointer, scope, ctx, keyOfReceiver),
                _ => throw new NSGetterRuntimeError("Cannot mutate read-only dialogue action target."),
            };
        }

        private static NeoValueOwnership ResolveRuntimeTargetOwnership(
            NeoClient client,
            Pointer pointer,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            object? keyOfReceiver)
        {
            if (!TryResolveTargetOwnership(client, pointer, scope, ctx, keyOfReceiver, out NeoValueOwnership ownership))
            {
                throw new NSGetterRuntimeError(
                    "Cannot write runtime-owned target because its value ownership could not be resolved.");
            }
            RequireWritableOwnership(ownership, WritabilityKind.Runtime);
            return ownership;
        }

        private static void RequireWritableOwnership(NeoValueOwnership ownership, string? writability)
        {
            if (ownership == NeoValueOwnership.Asset)
                throw new NSGetterRuntimeError(writability == null
                    ? "Cannot mutate read-only dialogue action target."
                    : "Cannot write runtime-owned target because its value is Asset-owned.");
        }

        private static bool TryInferTargetOwnership(
            NeoClient client,
            Pointer pointer,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            object? keyOfReceiver,
            out NeoValueOwnership ownership)
        {
            return TryResolveTargetOwnership(client, pointer, scope, ctx, keyOfReceiver, out ownership)
                && ownership != NeoValueOwnership.Asset;
        }

        private static bool TryResolveTargetOwnership(
            NeoClient client,
            Pointer pointer,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            object? keyOfReceiver,
            out NeoValueOwnership ownership)
        {
            ownership = NeoValueOwnership.Asset;
            if (pointer is StaticMemberPointer staticMember)
            {
                ownership = client.ResolveStaticOwnership(staticMember.memberId);
                return true;
            }
            object? resolvedTarget = pointer switch
            {
                ReferencePointer => null,
                KeyOfPointer keyOfPointer =>
                    keyOfReceiver ?? Eval(keyOfPointer.keyOf.pointer, scope, ctx),
                _ => Eval(pointer, scope, ctx),
            };
            NeoValueOwnership? contextualOwnership =
                NSGetterEvaluator.FindRowOwnershipByReference(
                    resolvedTarget,
                    ctx);
            if (contextualOwnership is not null)
            {
                ownership = contextualOwnership.Value;
                if (pointer is not KeyOfPointer)
                    return true;
            }
            string? rowId = pointer is ReferencePointer reference
                ? reference.valueId
                : FindValueId(resolvedTarget, ctx);
            if (contextualOwnership is null)
            {
                if (rowId is null)
                    return false;
                if (!client.TryGetValueOwnership(rowId, out ownership))
                {
                    // A held write can have made the row.
                    client.ObserveScriptWrites(rowId);
                    if (!client.TryGetValueOwnership(rowId, out ownership))
                        return false;
                }
            }
            // P93 §4. A class member write routes by the receiver row's
            // runtime-class member, so a Writable member of an asset row
            // resolves Session rather than the receiver's Asset.
            if (pointer is KeyOfPointer keyed
                && rowId is not null
                && TryResolveKeyedClassMember(client, keyed.keyOf, rowId, ownership, scope, ctx, out JsonMember? classMember, out string? childValueId))
            {
                ownership = client.ChildValueOwnership(classMember, ownership, childValueId);
            }
            return true;
        }

        private static bool TryResolveKeyedClassMember(
            NeoClient client,
            KeyOf keyOf,
            string receiverRowId,
            NeoValueOwnership receiverOwnership,
            NeoScriptScope scope,
            NSGetterEvaluator.Context ctx,
            out JsonMember? member, out string? childValueId)
        {
            member = null;
            childValueId = null;
            // A class member key compiles to a string literal, so the key
            // eval is a cached primitive read; it runs only for class rows.
            if (!client.TryGetValue(receiverOwnership, receiverRowId, out MemberValue? row)
                || row is not ObjectMemberValue { classId: string classId } record || classId.Length == 0
                || Eval(keyOf.key, scope, ctx) is not string key
                || !NSGetterEvaluator.TryResolveSurfaceMember(keyOf, null, classId, key, ctx, out member, out _))
                return false;
            client.EnsureMemberPartitionLoaded(member!, receiverRowId);
            childValueId = record.StoredFieldId(key);
            return true;
        }

        // A collapsed recipe omits the field. Write its virtual child at the
        // same deterministic id regardless of which collection syntax was used.
        private static string? CollectionFieldId(NeoClient client, string ownerId, string key)
        {
            if (client.TryGetValue(ownerId, out ObjectMemberValue? row) && row.StoredFieldId(key) is string stored)
                return stored;
            return client.TryGetVirtualClassChildValueId(ownerId, key, out var child) ? child : null;
        }

        private static string EnsureWritableRow(NeoClient client, string rowId, NeoValueOwnership ownership, NeoValueNode? node = null)
        {
            // Resolve targets without publishing a shadow. The write plan
            // clones the row only when preparing the mutation.
            if (ownership == NeoValueOwnership.Asset
                || !client.TryGetValueOwnership(rowId, ref node, out NeoValueOwnership currentOwnership)
                || currentOwnership != ownership)
            {
                throw new NSGetterRuntimeError(
                    $"Cannot mutate value '{rowId}' because it is not {ownership.ToString().ToLowerInvariant()}-owned.");
            }
            return rowId;
        }

        private static string? FindValueId(
            object? value,
            NSGetterEvaluator.Context ctx)
        {
            return NSGetterEvaluator.ValueIdOf(value, ctx);
        }

        /// <summary>
        /// The stored id a reference <c>Remove</c> matches entries against, of
        /// any entry kind; null for a detached value, which no stored list holds.
        /// </summary>
        private static string? ReferenceIdOf(object? value, NSGetterEvaluator.Context ctx) =>
            value is null ? null : NSGetterEvaluator.ReferenceKeyOf(value, ctx) as string;

        /// <summary>P112 §3.3. Whether entry <paramref name="entryId"/>'s Lookup row names <paramref name="targetId"/>.</summary>
        private static bool StoresTarget(NeoClient client, string entryId, string? targetId) =>
            client.TryGetValue(entryId, out ArrayMemberValue? entry)
            && entry.value is { Length: 1 } ids
            && ids[0] == targetId;

        /// <summary>The target a slot reference entry compares by, when <paramref name="entryMember"/> holds slot references.</summary>
        private static string? SlotTargetOf(object? value, JsonMember? entryMember, NSGetterEvaluator.Context ctx) =>
            value is NSSlotReference slot
                && entryMember is LookupMember lookup
                && NSGetterEvaluator.LookupSlotTarget(lookup, ctx) is not null
                ? slot.TargetId
                : null;

        private static bool ContainsStoredInterface(TypeInfo type) => type switch
        {
            CollectionTypeInfo collection => ContainsStoredInterface(collection.entryTypeInfo),
            TupleTypeInfo tuple => Array.Exists(tuple.elements, entry => ContainsStoredInterface(entry.typeInfo)),
            _ => type.type == MemberKind.Interface,
        };

        internal static void RequireStoredInterfaceValue(TypeInfo type, object? value, NSGetterEvaluator.Context ctx, string label)
        {
            if (value is null || !ContainsStoredInterface(type))
                return;
            if (type is CollectionTypeInfo collection)
            {
                var entries = new NSGetterEvaluator.CollectionSnapshot();
                entries.Take(value, ctx);
                for (int index = 0; index < entries.Count; index++)
                    RequireStoredInterfaceValue(collection.entryTypeInfo, entries.Resolve(index, ctx), ctx, label);
                return;
            }
            if (type is TupleTypeInfo tuple && value is RuntimeTuple values)
            {
                for (int index = 0; index < values.Count; index++)
                    RequireStoredInterfaceValue(tuple.elements[index].typeInfo, values[index], ctx, label);
                return;
            }
            if (type.type != MemberKind.Interface)
                return;
            if (NSGetterEvaluator.FindRowClassIdByReference(value, ctx) is not null)
                return;
            if (value is NeoBox or string or NeoTypeValue or CultureInfo or NumberFormatInfo or NSGetterEvaluator.NeoBuiltInComparer
                && NSGetterEvaluator.StoredInterfaceConforms(value, type, ctx))
                return;
            throw new NSGetterRuntimeError($"Stored interface member '{label}' requires an authored class value. Store sequence contents in a List.");
        }

        /// <summary>
        /// An object slot takes a class value by reference (P127 §1.2). A boxed
        /// collection can also move by reference when its owner was replaced.
        /// The released graph keeps the alias, but only one placed slot can take it.
        /// </summary>
        internal static bool TakesObjectByReference(object? value, NSGetterEvaluator.Context ctx)
        {
            if (value is NeoBox box)
                return box.ValueType.Head!.Type is MemberKind.List or MemberKind.Dictionary
                    && NSGetterEvaluator.FindRowReference(box, ctx) is { } row
                    && ctx.client.HeldByReleasedRoot(row.valueId, row.ownership)
                    && ctx.client.IsUnplacedOwnedValue(row.ownership, row.valueId);
            return value is NeoScriptObject || (value is not null
                && NSGetterEvaluator.FindRowClassIdByReference(value, ctx) is not null);
        }

        private static bool TryGetClassValueReferenceId(
            object? value,
            TypeInfo typeInfo,
            NSGetterEvaluator.Context ctx,
            out string? valueId)
        {
            valueId = null;
            RequireStoredInterfaceValue(typeInfo, value, ctx, "collection entry");
            // A replayed constructor projects its own box argument, including
            // a tuple's child graph, through the same destination-aware import
            // used for class arguments. Outside that replay, ordinary ownership applies.
            if (typeInfo.type == MemberKind.Object && value is NeoBox
                && NSGetterEvaluator.FindRowReference(value, ctx) is { } box
                && ctx.client.IsReferenceOwnedByReplayingVirtualInstance(box.ownership, box.valueId))
            {
                valueId = box.valueId;
                return true;
            }
            if (typeInfo.type == MemberKind.Object && TakesObjectByReference(value, ctx))
                return TryGetValueReferenceId(value, ctx, out valueId);
            if (typeInfo.type is not (MemberKind.Class or MemberKind.Interface))
                return false;
            return TryGetValueReferenceId(value, ctx, out valueId);
        }

        /// <summary>
        /// P113 §3.3. A write into an interface slot holds a row whose class
        /// implements the interface, and a row of a class the interface leaves
        /// open stores its own stamp (#2556). The slot is
        /// <paramref name="key"/> on <paramref name="ownerRowId"/>'s row, or
        /// the entries of the collection row <paramref name="ownerRowId"/>
        /// when <paramref name="key"/> is null.
        /// </summary>
        private static void RequireInterfaceSlotAdmits(
            NeoClient client,
            TypeInfo slotType,
            string valueId,
            string ownerRowId,
            string? key)
        {
            if (slotType is InterfaceTypeInfo interfaceType)
                RequireInterfaceAdmits(client, interfaceType.interfaceId, valueId, ownerRowId, key);
        }

        /// <inheritdoc cref="RequireInterfaceSlotAdmits(NeoClient, TypeInfo, string, string, string?)"/>
        private static void RequireInterfaceSlotAdmits(
            NeoClient client,
            JsonMember slot,
            string valueId,
            string ownerRowId,
            string? key)
        {
            if (slot is ClassMember { DeclaredInterfaceId: { } interfaceId })
                RequireInterfaceAdmits(client, interfaceId, valueId, ownerRowId, key);
        }

        private static void RequireInterfaceAdmits(
            NeoClient client,
            string interfaceId,
            string valueId,
            string ownerRowId,
            string? key)
        {
            if (client.InterfaceSlotRefusal(interfaceId, valueId, () => InterfaceSlotLabel(client, ownerRowId, key)) is { } refusal)
                throw new NSGetterRuntimeError(refusal);
        }

        private static string InterfaceSlotLabel(NeoClient client, string ownerRowId, string? key)
        {
            if (key is null)
                return client.TryInferMemberForValueId(ownerRowId, out JsonMember? collection) ? collection.name : ownerRowId;
            string? ownerClassId = client.TryGetValue(ownerRowId, out ObjectMemberValue? owner)
                ? NeoGeneratedTypesSupport.ResolveClassValueClassId(client, ownerRowId, owner)
                : null;
            if (ownerClassId is null || !client.TryGetClass(ownerClassId, out NeoSchemaClass? ownerClass))
                return key;
            return $"{ownerClass.name}.{key}";
        }

        private static bool TryGetInsertionReferenceId(JsonMember? member, object? value,
            NSGetterEvaluator.Context ctx, out string? id)
        {
            if (member is ListMember or DictionaryMember && value is not null
                && ctx.client.PendingScriptWrites?.CurrentCollectionAttachment(value, ctx) is { Row: { } row })
            {
                // This is only a candidate identity. Stage/import still validates
                // ownership; a Set can recognize its existing entry without sealing.
                id = row.id;
                return true;
            }
            if (member is ClassMember or ObjectMember)
                NSGetterEvaluator.ObserveReleasedClass(value, ctx);
            return TryGetValueReferenceId(value, ctx, out id);
        }

        private static bool TryGetValueReferenceId(
            object? value,
            NSGetterEvaluator.Context ctx,
            out string? valueId)
        {
            valueId = FindValueId(value, ctx);
            return !string.IsNullOrEmpty(valueId);
        }

        /// <summary>What a slot does with a value assigned to it (P127 §8.1).</summary>
        internal enum SlotWrite
        {
            /// <summary>The slot keeps its row and the value is written into it.</summary>
            Keep,
            /// <summary>The slot takes the unplaced or released collection row the value names.</summary>
            Share,
            /// <summary>Another slot still holds the slot's row, so the slot lets go of it and takes a fresh row.</summary>
            Release,
        }

        /// <summary>
        /// P127 §8.1. The one place a write decides how a slot treats the row
        /// it holds. A collection slot takes an unplaced collection's row
        /// instead of copying it in, as a C# field takes a local list: no
        /// stored slot owns that row yet. A collection a slot let go of is taken
        /// the same way, so its locals stay the slot's. A slot whose row another slot still
        /// holds lets go of the row, as a C# field set to null or to another
        /// list leaves the other holder its value. A Class value the slot
        /// takes by reference rebinds it, so it needs neither.
        /// </summary>
        /// <param name="slotOwnerId">The row that holds the slot, or <c>static:</c> and the member id.</param>
        /// <param name="currentId">The row the slot holds now, if any.</param>
        internal static SlotWrite ResolveSlotWrite(
            NeoClient client,
            JsonMember member,
            object? value,
            NeoValueOwnership ownership,
            string slotOwnerId,
            string? currentId,
            NSGetterEvaluator.Context ctx,
            out string? sharedId)
        {
            sharedId = null;
            if (member is ListMember or DictionaryMember && value is not null)
            {
                // A detached object is unplaced, and so is its slot's list.
                object? attached = NSGetterEvaluator.AttachDetachedCollection(value, ctx);
                if (TryGetValueReferenceId(attached, ctx, out string? sourceId)
                    && sourceId is not null
                    && sourceId != currentId
                    && client.TryGetValueOwnership(sourceId, out NeoValueOwnership sourceOwnership)
                    && ((sourceOwnership == ownership
                            || sourceOwnership == NeoValueOwnership.Session && ownership == client.PersistedOwnership)
                        && client.IsUnplacedOwnedValue(sourceOwnership, sourceId)
                        || client.TakesRetainedRoot(sourceOwnership, sourceId, ownership)))
                {
                    sharedId = sourceId;
                    return SlotWrite.Share;
                }
            }
            if (currentId is null
                || !client.IsSharedValue(currentId)
                || TryGetClassValueReferenceId(value, MemberKindInfo(member), ctx, out _))
                return SlotWrite.Keep;
            return client.ReleasesSharedRow(ownership, currentId, slotOwnerId) ? SlotWrite.Release : SlotWrite.Keep;
        }

        /// <summary>
        /// A fresh row holding <paramref name="value"/> for an entry slot that
        /// lets go of its shared row. A stored collection's contents are
        /// copied in, as they are into a row the slot keeps.
        /// </summary>
        private static string CreateReleasedEntryRow(
            NeoWritePlan plan,
            NeoClient client,
            NeoValueOwnership ownership,
            JsonMember entryMember,
            object? value,
            IReadOnlyDictionary<string, NeoGenericEnvEntry>? targetEnv,
            string path,
            string containerId,
            NSGetterEvaluator.Context ctx)
        {
            if (entryMember is ListMember or DictionaryMember && TryGetValueReferenceId(value, ctx, out _))
                value = NSGetterEvaluator.CopiedCollectionContents(value!, ctx);
            string id = NeoGeneratedTypesSupport.NewRowId();
            NeoTimestamp now = NeoTimestamp.Now();
            plan.Set(ownership, CreateValueRow(
                plan, client,
                ownership,
                entryMember,
                value,
                id,
                now,
                now,
                ctx,
                targetEnv,
                entryMember is ListMember or DictionaryMember
                    ? new NeoGeneratedTypesSupport.CollectionInsertion(plan, ctx, ownership) : null, path: path, pathContainerId: containerId));
            return id;
        }

        /// <summary>
        /// Adopts a referenced value into <paramref name="ownership"/> through
        /// the ordinary import funnel, retargeting cached rows when the import
        /// moved the source rather than copying it. Shared with the P49 §4.4
        /// constructor seam, which adopts Class values nested inside a
        /// call-site-supplied collection the same way an assignment adopts a
        /// Class member.
        /// </summary>
        internal static string ImportClassValueReference(
            NeoClient client,
            NeoValueOwnership ownership,
            string sourceValueId,
            NSGetterEvaluator.Context ctx,
            string? currentDestinationValueId = null)
        {
            try
            {
                bool hadSourceOwnership = client.TryGetValueOwnership(
                    sourceValueId,
                    out NeoValueOwnership sourceOwnership);
                string importedId = client.ImportValueReference(
                    ownership,
                    sourceValueId,
                    out HashSet<string>? movedIds,
                    currentDestinationValueId);
                if (movedIds is not null && hadSourceOwnership)
                {
                    NSGetterEvaluator.RetargetCachedRowsAfterMove(
                        ctx,
                        sourceOwnership,
                        ownership,
                        movedIds);
                }
                return importedId;
            }
            catch (InvalidOperationException ex)
            {
                throw new NSGetterRuntimeError(ex.Message, ex);
            }
        }

        private static TypeInfo MemberKindInfo(JsonMember member)
        {
            return member switch
            {
                NullMember => new PrimitiveTypeInfo { type = MemberKind.Null, required = member.Requirement == NeoMemberRequirementKind.Required },
                BoolMember => new PrimitiveTypeInfo { type = MemberKind.Bool, required = member.Requirement == NeoMemberRequirementKind.Required },
                IntMember => new PrimitiveTypeInfo { type = MemberKind.Int, required = member.Requirement == NeoMemberRequirementKind.Required },
                FloatMember => new PrimitiveTypeInfo { type = MemberKind.Float, required = member.Requirement == NeoMemberRequirementKind.Required },
                StringMember => new PrimitiveTypeInfo { type = MemberKind.String, required = member.Requirement == NeoMemberRequirementKind.Required },
                Vector2Member => new PrimitiveTypeInfo { type = MemberKind.Vector2, required = member.Requirement == NeoMemberRequirementKind.Required },
                Vector2IntMember => new PrimitiveTypeInfo { type = MemberKind.Vector2Int, required = member.Requirement == NeoMemberRequirementKind.Required },
                Vector3Member => new PrimitiveTypeInfo { type = MemberKind.Vector3, required = member.Requirement == NeoMemberRequirementKind.Required },
                Vector3IntMember => new PrimitiveTypeInfo { type = MemberKind.Vector3Int, required = member.Requirement == NeoMemberRequirementKind.Required },
                ColorMember => new PrimitiveTypeInfo { type = MemberKind.Color, required = member.Requirement == NeoMemberRequirementKind.Required },
                DecimalMember => new PrimitiveTypeInfo { type = MemberKind.Decimal, required = member.Requirement == NeoMemberRequirementKind.Required },
                ClassMember classMember => classMember.DeclaredTypeInfo(
                    member.Requirement == NeoMemberRequirementKind.Required,
                    null),
                EnumMember enumMember => new EnumTypeInfo
                {
                    type = MemberKind.Enum,
                    required = member.Requirement == NeoMemberRequirementKind.Required,
                    enumId = enumMember.enumId,
                },
                _ => new PrimitiveTypeInfo { type = member.kind, required = member.Requirement == NeoMemberRequirementKind.Required },
            };
        }

        private static JsonMember MemberFromTypeInfo(TypeInfo typeInfo)
        {
            JsonMember member = CreateMemberFromTypeInfo(typeInfo);
            if (typeInfo.required)
                member.Requirement = NeoMemberRequirementKind.Required;
            return member;
        }

        private static JsonMember CreateMemberFromTypeInfo(TypeInfo typeInfo)
        {
            var id = "__neo_dialogue_action_value";
            switch (typeInfo.type)
            {
                case MemberKind.Null:
                    return new NullMember { id = id, kind = MemberKind.Null };
                case MemberKind.Bool:
                    return new BoolMember { id = id, kind = MemberKind.Bool };
                case MemberKind.Int:
                    return new IntMember { id = id, kind = MemberKind.Int };
                case MemberKind.Float:
                    return new FloatMember { id = id, kind = MemberKind.Float };
                case MemberKind.String:
                    return new StringMember { id = id, kind = MemberKind.String };
                case MemberKind.Vector2:
                    return new Vector2Member { id = id, kind = MemberKind.Vector2 };
                case MemberKind.Vector2Int:
                    return new Vector2IntMember { id = id, kind = MemberKind.Vector2Int };
                case MemberKind.Vector3:
                    return new Vector3Member { id = id, kind = MemberKind.Vector3 };
                case MemberKind.Vector3Int:
                    return new Vector3IntMember { id = id, kind = MemberKind.Vector3Int };
                case MemberKind.Color:
                    return new ColorMember { id = id, kind = MemberKind.Color };
                case MemberKind.Decimal:
                    // A Decimal write flows through MemberValueFactory as
                    // a DecimalMember → StringMemberValue row
                    // (specs/decimal-member.md decision 5); the payload is
                    // the canonical decimal string the evaluator produced.
                    return new DecimalMember { id = id, kind = MemberKind.Decimal };
                case MemberKind.Object:
                    return new ObjectMember
                    {
                        id = id,
                        kind = MemberKind.Object,
                        objectType = ((ObjectTypeInfo)typeInfo).objectType,
                    };
                case MemberKind.Class:
                    return new ClassMember
                    {
                        id = id,
                        kind = MemberKind.Class,
                        DeclaredClassId = ((ClassTypeInfo)typeInfo).classId,
                    };
                case MemberKind.List:
                    return new ListMember
                    {
                        id = id,
                        kind = MemberKind.List,
                        entryMemberId = id,
                    };
                case MemberKind.Set:
                    return new SetMember
                    {
                        id = id,
                        kind = MemberKind.Set,
                        entryMemberId = id,
                    };
                case MemberKind.Dictionary:
                    var collectionTypeInfo = (CollectionTypeInfo)typeInfo;
                    return new DictionaryMember
                    {
                        id = id,
                        kind = MemberKind.Dictionary,
                        entryMemberId = id,
                        KeyKind = collectionTypeInfo.keyTypeInfo is not null ? NeoDictionaryKeyKind.Value
                            : collectionTypeInfo.keyEnumId is null ? NeoDictionaryKeyKind.String : NeoDictionaryKeyKind.Enum,
                        keyMemberId = collectionTypeInfo.keyTypeInfo is { } keyType
                            ? NeoTypeBindingViews.Id(NeoTypeBindings.FromTypeInfo(keyType)) : null,
                        keyEnumId = collectionTypeInfo.keyEnumId,
                    };
                case MemberKind.Enum:
                    return new EnumMember
                    {
                        id = id,
                        kind = MemberKind.Enum,
                        enumId = ((EnumTypeInfo)typeInfo).enumId,
                    };
                case MemberKind.Lookup:
                    return new LookupMember
                    {
                        id = id,
                        kind = MemberKind.Lookup,
                        collectionMemberId = id,
                    };
                case MemberKind.NSAction:
                    // A `+=`/`-=` subscription writes the whole listener set
                    // through this path (P62 §3.3); the signature is not part
                    // of the row, so the synthetic member carries none.
                    return new ActionMember
                    {
                        id = id,
                        kind = MemberKind.NSAction,
                        argumentTypes = Array.Empty<FunctionArgumentTypeInfo>(),
                    };
                default:
                    throw new NSGetterRuntimeError(
                        $"Unsupported write target type '{typeInfo.type}'.");
            }
        }

        private static TypeInfo EntryTypeInfo(TypeInfo typeInfo)
        {
            if (typeInfo is LookupTypeInfo lookupTypeInfo)
            {
                return lookupTypeInfo.entryTypeInfo;
            }
            if (typeInfo is CollectionTypeInfo collectionTypeInfo)
            {
                return collectionTypeInfo.entryTypeInfo;
            }
            throw new NSGetterRuntimeError("Collection target is missing entry type info.");
        }

        private static MemberValue CreateValueRow(
            NeoWritePlan plan,
            NeoClient client,
            NeoValueOwnership ownership,
            JsonMember member,
            object? value,
            string id,
            NeoTimestamp createdAt,
            NeoTimestamp updatedAt,
            NSGetterEvaluator.Context ctx,
            IReadOnlyDictionary<string, NeoGenericEnvEntry>? targetEnv = null,
            NeoGeneratedTypesSupport.CollectionInsertion? insertion = null,
            string? path = null,
            string? pathContainerId = null)
        {
            client.RequireStoredValue(member, value, path, script: true, pathContainerId: pathContainerId, environment: targetEnv);
            // A whole assignment binds the slot's own collection itself.
            bool bindAlias = insertion is { ReplacesCollection: false } && insertion.Reserve(member, value);
            if (member is ClassMember comparerSlot && NSGetterEvaluator.UnwrapComparer(value) is { } builtInComparer)
            {
                var held = NSGetterEvaluator.ComparerType(builtInComparer, ctx);
                var expected = NeoTypeBindings.FromTypeInfo(NeoNSFunctionRuntime.TypeInfoFromBindingMember(
                    client, comparerSlot, targetEnv ?? NeoGenericResolution.EmptyEnv, new HashSet<string>()));
                if (!NeoInterfaceDispatch.Of(client).Converts(held, expected))
                    throw new NSGetterRuntimeError($"Comparer cannot be stored in '{member.name}'.");
                var box = NeoBox.Of(held, builtInComparer);
                var wrapped = NeoValuePayload.Boxed(builtInComparer.StoredPayload(), held, null, Array.Empty<MemberValue>(), box);
                return MemberValueFactory.Create(new ObjectMember { id = member.id, name = member.name, kind = MemberKind.Object }, wrapped, id, createdAt, updatedAt);
            }
            object? originalValue = value;
            if (member is ClassMember { DeclaredInterfaceId: not null })
            {
                RequireStoredInterfaceValue(NeoNSFunctionRuntime.TypeInfoFromBindingMember(
                    client, member, targetEnv ?? NeoGenericResolution.EmptyEnv, new HashSet<string>()), value, ctx, member.name);
                if (value is NeoBox or string or NeoTypeValue or CultureInfo or NumberFormatInfo)
                {
                    var slot = new ObjectMember { id = member.id, name = member.name, kind = MemberKind.Object };
                    var boxed = NeoGeneratedTypesSupport.EvaluatorObjectPayload(client, slot, ownership, value, ctx, id, plan);
                    return MemberValueFactory.Create(member, boxed, id, createdAt, updatedAt);
                }
            }
            LocalCollectionSelections.Occurrence? localSelection = null;
            if (member is LookupMember lookup && value is not null)
            {
                localSelection = LocalCollectionSelections.Capture(plan, ownership, id, lookup, value, ctx, targetEnv);
                value = localSelection is not null ? Array.Empty<string>()
                    : NeoGeneratedTypesSupport.ConstructorLookupIds(value, lookup, ctx, targetEnv);
            }
            // P127 §1.3. A box stores its payload beside its held type.
            if (member is ObjectMember objectSlot && value is NeoBox or NeoTypeValue or CultureInfo or NumberFormatInfo or NSGetterEvaluator.NeoBuiltInComparer)
                value = NeoGeneratedTypesSupport.EvaluatorObjectPayload(client, objectSlot, ownership, value!, ctx, id, plan, insertion);
            // P67 §6. A script variant value stores as its pair.
            if (value is NeoVariantReference variant)
            {
                value = new VariantRefValue
                {
                    classId = variant.classId,
                    variantId = variant.variantId,
                    rowValueId = variant.rowValueId,
                };
            }
            value = NeoGeneratedTypesSupport.MaterializeCollectionAssignment(client, member, value, ownership, ctx, plan, targetEnv, insertion,
                currentDestinationValueId: id);
            var payload = value is INeoValuePayloadProvider provider
                ? provider.ToNeoValuePayload()
                : value;
            client.StageWritablePayloadRows(plan, ownership, payload);
            MemberValue row = MemberValueFactory.Create(
                member,
                payload,
                id,
                createdAt,
                updatedAt);
            if (originalValue is NeoBox)
                plan.HeldBy?.SetAttachedRow(ownership, originalValue, row);
            if (localSelection is not null)
                localSelection.Row = (ArrayMemberValue)row;
            if (bindAlias)
                insertion!.Publish(member, originalValue, row);
            return row;
        }

        /// <summary>
        /// An entry's value as a read returns it. A localized String entry
        /// stores its text id, so matching a script's value compares its text.
        /// A tuple's child ids resolve to tuple values before comparison.
        /// </summary>
        private static object? ReadEntryValue(
            MemberValue entry,
            JsonMember? entryMember,
            NSGetterEvaluator.Context ctx,
            NeoValueOwnership? ownership = null) =>
            entryMember is TupleMember
                ? NSGetterEvaluator.ResolveValueIfId(entry.id, ctx, ownership, entryMember)
                : entry is StringMemberValue text && entryMember is StringMember stringMember
                    ? NSGetterEvaluator.ResolveStringValue(text, stringMember, ctx, ownership ?? ctx.valueOwnership)
                    : ReadRowValue(entry);

        private static object? ReadRowValue(MemberValue row)
        {
            return row switch
            {
                BoolMemberValue b => b.value,
                NumberMemberValue n => n.value,
                StringMemberValue s => s.value,
                ArrayMemberValue a => a.value,
                ObjectMemberValue o => o.value,
                ActionMemberValue a => a.value,
                Vector2MemberValue v => v.value,
                Vector3MemberValue v => v.value,
                ColorMemberValue c => c.value,
                NullMemberValue => null,
                _ => null,
            };
        }

        private static double ToDouble(object? value, string name)
        {
            switch (value)
            {
                case double d:
                    return d;
                case float f:
                    return f;
                case int i:
                    return i;
                case long l:
                    return l;
                default:
                    throw new NSGetterRuntimeError($"{name} must be numeric.");
            }
        }

        private static int ToInt(object? value, string name)
        {
            var numeric = ToDouble(value, name);
            if (!NeoNumbers.IsWhole(numeric))
            {
                throw new NSGetterRuntimeError($"{name} must be an integer.", NeoErrorContract.NeoArgumentError);
            }
            return (int)numeric;
        }

        private static string ToStringKey(object? value, string name)
        {
            if (value is string s)
                return s;
            throw new NSGetterRuntimeError($"{name} must be a string.");
        }

        private static string ResolveLookupSelectionId(
            NeoClient client,
            LookupTypeInfo lookupTypeInfo,
            object? value,
            NSGetterEvaluator.Context ctx)
        {
            // P112: a slot reference's entry is the id of the row it names.
            if (lookupTypeInfo.entryTypeInfo is ReferenceTypeInfo)
            {
                return value is NSSlotReference reference
                    ? reference.TargetId
                    : value as string ?? throw new NSGetterRuntimeError(
                        $"A set of references was given a {NeoDiagnostic.NameOf(value)}, not a reference.");
            }
            // A dialogue set reads as the Set<string> of its dialogue ids (P105).
            if (lookupTypeInfo.collectionMemberId is null
                && lookupTypeInfo.entryTypeInfo.type is MemberKind.Enum or MemberKind.DialogueLookup or MemberKind.String)
            {
                if (value is object?[] { Length: 1 } selection)
                    value = selection[0];
                string? selectionId = NeoScriptValueMarshaller.EnumOptionId(value);
                if (string.IsNullOrEmpty(selectionId))
                {
                    throw new NSGetterRuntimeError("Set mutation requires one enum option or dialogue id.");
                }
                return selectionId!;
            }
            if (lookupTypeInfo.collectionMemberId is null)
                return ResolveUnboundSelectionId(client, lookupTypeInfo, value, ctx);
            if (!client.TryGetMember(lookupTypeInfo.collectionMemberId, out JsonMember? collectionMember))
            {
                throw new NSGetterRuntimeError(
                    $"Lookup collection member '{lookupTypeInfo.collectionMemberId}' was not found.");
            }
            string? collectionValueId = client.TryResolveLookupCollectionValueId(
                collectionMember.id,
                lookupTypeInfo.collectionValueId,
                out string? resolvedCollectionValueId)
                    ? resolvedCollectionValueId
                    : null;
            if (collectionValueId is null || !client.TryGetValue(collectionValueId, out MemberValue? collectionValue))
            {
                throw new NSGetterRuntimeError(
                    $"Lookup collection value '{collectionValueId ?? "<null>"}' was not found.");
            }

            if (lookupTypeInfo.entryTypeInfo.type == MemberKind.Class)
            {
                string? valueId = value is string id
                    ? id
                    : FindValueId(value, ctx);
                if (string.IsNullOrWhiteSpace(valueId))
                {
                    throw new NSGetterRuntimeError(
                        "Lookup set class argument must be a selected value id or generated class value.");
                }
                if (!LookupAdmission(client, collectionMember, collectionValue, ctx).Ids.Contains(valueId!))
                {
                    throw new NSGetterRuntimeError(
                        $"Lookup selection id '{valueId}' is not present in the configured lookup collection.");
                }
                return valueId!;
            }

            string? matchedValueId = FindLookupCollectionValueByPayload(client, collectionMember, collectionValue, value, ctx);
            if (matchedValueId is null)
            {
                throw new NSGetterRuntimeError(
                    "Lookup set argument was not found in the configured lookup collection.");
            }
            return matchedValueId;
        }

        /// <summary>An unbound reference (P107) selects any stored row of its entry class.</summary>
        private static string ResolveUnboundSelectionId(
            NeoClient client,
            LookupTypeInfo lookupTypeInfo,
            object? value,
            NSGetterEvaluator.Context ctx)
        {
            string? valueId = value is string id
                ? id
                : FindValueId(value, ctx);
            if (string.IsNullOrWhiteSpace(valueId))
            {
                throw new NSGetterRuntimeError(
                    "Reference set argument must be a stored row id or generated class value.");
            }
            string? classId = (lookupTypeInfo.entryTypeInfo as ClassTypeInfo)?.classId;
            if (!NeoMemberLookup.IsStoredRowOf(client, valueId!, classId))
            {
                throw new NSGetterRuntimeError(
                    $"Reference selection id '{valueId}' is not a stored row of the reference's type.");
            }
            return valueId!;
        }

        private static string? FindLookupCollectionValueByPayload(
            NeoClient client,
            JsonMember collectionMember,
            MemberValue collectionValue,
            object? value,
            NSGetterEvaluator.Context ctx)
        {
            var index = LookupAdmission(client, collectionMember, collectionValue, ctx);
            return value is null ? index.NullId : index.Values.TryGetValue(value, out string? id) ? id : null;
        }

        private sealed class LookupAdmissionIndex
        {
            internal int Generation = -1;
            internal long Revision = -1;
            internal readonly Dictionary<string, LookupAdmissionEntries> Collections = new();
        }
        private sealed class LookupAdmissionEntries
        {
            internal readonly HashSet<string> Ids = new();
            internal readonly Dictionary<object, string> Values;
            internal LookupAdmissionEntries(NSGetterEvaluator.Context ctx) => Values = new(new NSGetterEvaluator.JsValueComparer(ctx));
            internal string? NullId;
        }
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<NeoScriptAllocationTracker, LookupAdmissionIndex> lookupAdmissions = new();

        private static LookupAdmissionEntries LookupAdmission(NeoClient client, JsonMember member, MemberValue collection, NSGetterEvaluator.Context ctx)
        {
            var cache = lookupAdmissions.GetOrCreateValue(ctx.allocationTracker);
            if (ctx.allocationTracker.ActiveExecutionCount == 0 || cache.Generation != ctx.allocationTracker.Generation || cache.Revision != client.WriteRevision)
            {
                cache.Collections.Clear();
                cache.Generation = ctx.allocationTracker.Generation;
                cache.Revision = client.WriteRevision;
            }
            if (cache.Collections.TryGetValue(collection.id, out var existing))
                return existing;
            var index = new LookupAdmissionEntries(ctx);
            JsonMember? entryMember = client.TryResolveCollectionEntryMember(member, collection);
            foreach (string childId in NeoMemberLookup.ResolveCollectionEntryIds(client, member, collection))
            {
                index.Ids.Add(childId);
                if (entryMember is ClassMember || !client.TryGetValue(childId, out MemberValue? child))
                    continue;
                object? payload = ReadEntryValue(child, entryMember, ctx);
                if (payload is null)
                    index.NullId ??= childId;
                else if (!index.Values.ContainsKey(payload))
                    index.Values.Add(payload, childId);
            }
            cache.Collections[collection.id] = index;
            return index;
        }

        private static bool JsEqual(object? a, object? b)
        {
            if (a == null || b == null)
                return a == null && b == null;
            if (a is double da && b is double db)
                return da == db;
            if (a is double da2 && b is int ib)
                return da2 == ib;
            if (a is int ia && b is double db2)
                return ia == db2;
            if (a is string left && b is string right)
                return left == right;
            if (a is bool first && b is bool second)
                return first == second;
            return ReferenceEquals(a, b);
        }

        private static VariablePointer? CollectionVariable(Pointer pointer)
        {
            while (pointer is ForceUnwrapPointer unwrap)
                pointer = unwrap.pointer;
            return pointer as VariablePointer;
        }

        // A local list's Add, which grows a LocalList rather than copying.
        private static bool IsLocalListAdd(CollectionCallInstruction instruction) =>
            instruction.mutation == CollectionMutationKind.Add
            && instruction.target.typeInfo.type != MemberKind.Lookup;

        // Keeps a grown list in its slot; any other binding takes its snapshot.
        private static void StoreLocalList(NeoScriptScope scope, VariablePointer variable, LocalList list)
        {
            if (!scope.AssignLocalList(variable, list))
                scope.Assign(variable, list.Snapshot());
        }

        private static object? MutateLocalCollection(
            object? local,
            TypeInfo collectionType,
            string mutation,
            object?[] args,
            bool reference,
            NSGetterEvaluator.Context ctx)
        {
            if (collectionType is LookupTypeInfo lookup && args.Length > 0
                && (lookup.entryTypeInfo.type == MemberKind.Enum
                    || lookup.entryTypeInfo.type == MemberKind.DialogueLookup))
            {
                args[0] = ResolveLookupSelectionId(ctx.client, lookup, args[0], ctx);
            }
            local = NSGetterEvaluator.RuntimeCollection(local, ctx);
            if (local is object?[] setSource && collectionType is LookupTypeInfo setType)
                local = NSGetterEvaluator.MakeRuntimeSet(setSource, reference,
                    setType.entryTypeInfo.type is MemberKind.Enum or MemberKind.DialogueLookup, ctx, decimalEntries: setType.entryTypeInfo.type == MemberKind.Decimal);
            if (local is RuntimeSet set)
            {
                switch (mutation)
                {
                    case CollectionMutationKind.Add:
                        set.Add(NSGetterEvaluator.RuntimeSetKey(args[0], set, ctx), args[0]);
                        break;
                    case CollectionMutationKind.Remove:
                        set.Remove(NSGetterEvaluator.RuntimeSetKey(args[0], set, ctx));
                        break;
                    case CollectionMutationKind.Clear:
                        set.Clear();
                        break;
                    default:
                        throw new NSGetterRuntimeError("Set only supports Add, Remove, and Clear.");
                }
                return set;
            }
            JsonMember? entryMember = NSGetterEvaluator.CollectionEntryMember(local, ctx);
            bool values = NSGetterEvaluator.HoldsValues(local);
            if (local is object?[] array)
            {
                // An Add builds its result directly; the List round trip
                // below costs two more copies and allocations per entry.
                if ((mutation == CollectionMutationKind.Add || mutation == CollectionMutationKind.Insert)
                    && collectionType.type != MemberKind.Lookup)
                {
                    int index = mutation == CollectionMutationKind.Insert
                        ? ToInt(args[0], "Insert index") : array.Length;
                    if (index < 0 || index > array.Length)
                        throw NeoCollectionErrors.ListInsertRange();
                    var added = new object?[array.Length + 1];
                    Array.Copy(array, 0, added, 0, index);
                    Array.Copy(array, index, added, index + 1, array.Length - index);
                    added[index] = args[mutation == CollectionMutationKind.Insert ? 1 : 0];
                    return NSGetterEvaluator.KeepDerived(added, entryMember, values);
                }
                var arrayList = new List<object?>(array);
                MutateLocalList(arrayList, collectionType.type, mutation, args, reference, values ? null : entryMember, EntryTypeInfo(collectionType).type == MemberKind.Decimal, ctx);
                // A missing Remove leaves the same array and its active cursors in place.
                if (mutation == CollectionMutationKind.Remove && arrayList.Count == array.Length)
                    return array;
                var mutated = new object?[arrayList.Count];
                arrayList.CopyTo(mutated);
                return NSGetterEvaluator.KeepDerived(mutated, entryMember, values);
            }
            if (local is List<object?> list)
            {
                MutateLocalList(list, collectionType.type, mutation, args, reference, values ? null : entryMember, EntryTypeInfo(collectionType).type == MemberKind.Decimal, ctx);
                return list;
            }
            if (local is IDictionary<string, object?> dict)
            {
                MutateLocalDictionary(dict, mutation, args, (collectionType as CollectionTypeInfo)?.keyEnumId, ctx);
                return dict;
            }
            throw new NSGetterRuntimeError("Collection mutation target must be a list or dictionary.");
        }

        private static void MutateLocalList(
            List<object?> list,
            MemberKind collectionKind,
            string mutation,
            object?[] args,
            bool reference,
            JsonMember? entryMember,
            bool decimalEntries,
            NSGetterEvaluator.Context ctx)
        {
            switch (mutation)
            {
                case CollectionMutationKind.Insert:
                    int index = ToInt(args[0], "Insert index");
                    if (index < 0 || index > list.Count)
                        throw NeoCollectionErrors.ListInsertRange();
                    list.Insert(index, args[1]);
                    return;
                case CollectionMutationKind.Add:
                    if (collectionKind == MemberKind.Lookup)
                    {
                        foreach (object? entry in list)
                        {
                            if (reference
                                    ? NSGetterEvaluator.ReferenceEqual(entry, args[0], ctx)
                                    : JsEqual(entry, args[0]))
                                return;
                        }
                    }
                    list.Add(args[0]);
                    return;
                case CollectionMutationKind.Remove:
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (reference && args[0] is not null)
                        {
                            if (!NSGetterEvaluator.ReferenceEqual(list[i], args[0], ctx))
                                continue;
                        }
                        else
                        {
                            object? entry = entryMember is null
                                ? list[i]
                                : NSGetterEvaluator.ResolveValueIfId(list[i], ctx, member: entryMember);
                            if (!NSGetterEvaluator.CollectionValueEqual(entry, args[0], decimalEntries, ctx))
                                continue;
                        }
                        list.RemoveAt(i);
                        break;
                    }
                    return;
                case CollectionMutationKind.RemoveAt:
                    int at = ToInt(args[0], "RemoveAt index");
                    if (at < 0 || at >= list.Count)
                        throw NeoCollectionErrors.ListIndexRange();
                    list.RemoveAt(at);
                    return;
                case CollectionMutationKind.Clear:
                    list.Clear();
                    return;
                default:
                    throw new NSGetterRuntimeError($"Unsupported collection mutation '{mutation}'.");
            }
        }

        private static void MutateLocalDictionary(
            IDictionary<string, object?> dict,
            string mutation,
            object?[] args,
            string? keyEnumId,
            NSGetterEvaluator.Context ctx)
        {
            switch (mutation)
            {
                case CollectionMutationKind.Add:
                    if (dict is RuntimeDictionary typed)
                    {
                        typed.AddKey(args[0], args[1]);
                        return;
                    }
                    string key = ToStringKey(args[0], "Dictionary Add key");
                    if (dict.ContainsKey(key))
                        throw NeoHashingErrors.DuplicateKey(NSGetterEvaluator.DictionaryKeyText(keyEnumId, key, ctx));
                    dict.Add(key, args[1]);
                    NSGetterEvaluator.InvalidateCollectionEnumeration(dict, ctx);
                    return;
                case CollectionMutationKind.Remove:
                    if (dict is RuntimeDictionary runtime)
                        runtime.RemoveKey(args[0]);
                    else
                        dict.Remove(ToStringKey(args[0], "Dictionary Remove key"));
                    return;
                case CollectionMutationKind.Clear:
                    dict.Clear();
                    return;
                default:
                    throw new NSGetterRuntimeError($"Unsupported dictionary mutation '{mutation}'.");
            }
        }

        private abstract class NeoResolvedWriteTarget
        {
            public abstract object? ReadCurrentValue(
                NeoClient client,
                NSGetterEvaluator.Context ctx);

            public abstract void Write(
                NeoClient client,
                object? value,
                NSGetterEvaluator.Context ctx);
        }

        /// <summary>An entry of a collection its slot let go of.</summary>
        private sealed class NeoLocalEntryWriteTarget : NeoResolvedWriteTarget
        {
            private readonly object collection;
            private readonly object? key;

            internal NeoLocalEntryWriteTarget(object collection, object? key)
            {
                this.collection = collection;
                this.key = key;
            }

            public override object? ReadCurrentValue(NeoClient client, NSGetterEvaluator.Context ctx) =>
                NSGetterEvaluator.RuntimeCollection(collection, ctx) switch
                {
                    object?[] list => list[ListIndex(list)],
                    RuntimeDictionary typed => typed.TryGetKeyValue(key, out object? value) ? value : null,
                    IDictionary<string, object?> dictionary => dictionary.TryGetValue(ToStringKey(key, "Dictionary key"), out object? value) ? value : null,
                    _ => null,
                };

            public override void Write(NeoClient client, object? value, NSGetterEvaluator.Context ctx)
            {
                object? current = NSGetterEvaluator.RuntimeCollection(collection, ctx);
                if (current is object?[] list)
                {
                    list[ListIndex(list)] = value;
                    NSGetterEvaluator.InvalidateCollectionEnumeration(list, ctx);
                }
                else if (current is RuntimeDictionary typed)
                    typed.SetKey(key, value);
                else
                {
                    ((Dictionary<string, object?>)current!)[ToStringKey(key, "Dictionary assignment key")] = value;
                    NSGetterEvaluator.InvalidateCollectionEnumeration(current, ctx);
                }
            }

            private int ListIndex(object?[] list)
            {
                if (key is string)
                    throw new NSGetterRuntimeError(ListIdAssignmentError);
                int index = ToInt(key, "List assignment index");
                return index >= 0 && index < list.Length ? index : throw NeoCollectionErrors.ListIndexRange();
            }
        }

        private static void PrepareWrite(NeoClient client, Action<NeoWritePlan> prepare, NeoWritePlan? preparedPlan = null)
        {
            using var immediate = preparedPlan == null ? new NeoWritePlan.Immediate(client) : default;
            var plan = preparedPlan ?? immediate.Plan;
            try
            {
                using (client.ReadCandidate(plan))
                    prepare(plan);
                if (preparedPlan is null && (plan.Rows.Count != 0 || plan.Bindings.Count != 0))
                    plan.Commit();
            }
            catch
            {
                if (!plan.Installed)
                    plan.LocalSelections?.Discard();
                throw;
            }
        }

        /// <summary>
        /// Stages one mutation of collection <paramref name="rowId"/> into
        /// the client's held batch, or into a batch of its own that commits
        /// now unless <paramref name="preparedPlan"/> belongs to the caller.
        /// </summary>
        private static void WriteCollection(NeoClient client, string rowId, NeoWritePlan? preparedPlan, Action<NeoWriteBatch> mutate)
        {
            NeoWriteBatch? held = preparedPlan is null ? client.ScriptWriteBatch(rowId) : null;
            NeoWriteBatch batch = held ?? new NeoWriteBatch(preparedPlan ?? new NeoWritePlan(client), held: false);
            batch.Stage(mutate);
            if (held is not null)
            {
                client.CommitScriptMoves();
                return;
            }
            batch.Prepare();
            if (preparedPlan is null && (batch.Plan.Rows.Count != 0 || batch.Plan.Bindings.Count != 0))
                batch.Plan.Commit();
        }

        private static string PrepareWritableRow(NeoWritePlan plan, NeoClient client,
            string rowId, NeoValueOwnership ownership)
        {
            EnsureWritableRow(client, rowId, ownership);
            if (!plan.TryGet(ownership, rowId, out MemberValue? row))
                throw new NSGetterRuntimeError($"Missing target row '{rowId}'.");
            plan.Set(ownership, client.CloneRowForWrite(row), silent: true);
            return rowId;
        }

        private static void StoreWritableRow(NeoWritePlan plan,
            NeoValueOwnership ownership, MemberValue row, NSGetterEvaluator.Context ctx)
        {
            plan.Set(ownership, row);
            plan.AfterCommit(() => NSGetterEvaluator.RefreshCachedRowAfterWrite(row, ctx, ownership));
        }

        // A member built from a TypeInfo names no schema entry member, so it
        // can't reach a nested List or Dictionary's entries. Building or
        // releasing one takes the schema member instead.
        private static JsonMember RowMember(NeoClient client, string valueId, TypeInfo typeInfo) =>
            typeInfo.type is MemberKind.List or MemberKind.Set or MemberKind.Dictionary
                && client.TryInferMemberForValueId(valueId, out JsonMember? member)
                ? member : MemberFromTypeInfo(typeInfo);

        // A generic entry has no type-info member either: its row's binding
        // closes it. A reference entry is a Lookup row, and the IR types a
        // handle reference as its target's Class (P112 §5.2). An interface
        // entry's member carries the interface its writes check (P113 §3.5).
        /// <summary>
        /// The environment a collection row's new entries are created in: its
        /// stamp, or what its typeSource resolves to one hop away (P127 §12.1).
        /// A collection no member holds, such as a NeoScript local's, is
        /// ownerless, so only its own stamp can close it.
        /// </summary>
        internal static IReadOnlyDictionary<string, NeoGenericEnvEntry> CollectionRowEnv(NeoClient client, MemberValue? row, JsonMember? collection = null)
        {
            if (row is null)
                return NeoGenericResolution.EmptyEnv;
            // A closed stamp is authoritative. Otherwise use the declaration
            // already bound to the collection, including its source checks.
            if (row.genericBindings is { } stamp)
                return NeoGenericResolution.EnvFromStamp(client, stamp);
            if (collection is not (ListMember or DictionaryMember) && !client.TryInferMemberForValueId(row.id, out collection))
                return NeoGenericResolution.EnvFromStamp(client, row.genericBindings ?? NeoTypeSources.OriginStamp(client, row));
            return NeoGenericResolution.RowEnv(client, row, collection);
        }

        /// <summary>
        /// A null entry the call site types as nullable. One static serves
        /// <c>Box&lt;Cat&gt;</c> and <c>Box&lt;Cat?&gt;</c>, so its stamp may read required.
        /// </summary>
        private static JsonMember NullableEntry(JsonMember entry, object? value, TypeInfo entryTypeInfo)
        {
            if (value is not null || entryTypeInfo.required || entry.Requirement != NeoMemberRequirementKind.Required)
                return entry;
            JsonMember optional = entry.ShallowClone();
            optional.DeclaredRequirement = NeoMemberRequirementKind.Optional;
            return optional;
        }

        private static JsonMember EntryMember(NeoClient client, MemberValue collectionRow, TypeInfo entryTypeInfo) =>
            NamesEntryMember(entryTypeInfo)
                && client.TryInferMemberForValueId(collectionRow.id, out JsonMember? collection)
                && client.TryResolveCollectionEntryMember(collection, collectionRow) is JsonMember entry
                ? entry : MemberFromTypeInfo(entryTypeInfo);

        /// <summary>
        /// <see cref="EntryMember(NeoClient, MemberValue, TypeInfo)"/> for a
        /// collection the batch stages, which it may have added to another
        /// collection itself, so no committed row places it yet.
        /// </summary>
        private static JsonMember EntryMember(NeoWriteBatch batch, NeoWriteBatch.PendingCollection collection, TypeInfo entryTypeInfo)
        {
            if (NamesEntryMember(entryTypeInfo))
            {
                batch.ResolveMembers(collection);
                if (collection.EntryMember is JsonMember entry)
                    return entry;
            }
            return EntryMember(batch.Plan.Client, collection.Row, entryTypeInfo);
        }

        // A Lookup entry's member declares its target, which a member built
        // from the IR's Lookup spelling lacks.
        private static bool NamesEntryMember(TypeInfo entryTypeInfo) =>
            entryTypeInfo.type is MemberKind.List or MemberKind.Set or MemberKind.Dictionary or MemberKind.Tuple or MemberKind.Generic
                or MemberKind.Class or MemberKind.Interface or MemberKind.Reference or MemberKind.Lookup;

        /// <summary>
        /// Stages a writable copy of authored collection row <paramref name="id"/>,
        /// whose entry a write replaces in place: the collection joins the
        /// writable store before its entry does.
        /// </summary>
        private static void ShadowAuthoredRow(NeoWritePlan plan, NeoClient client, NeoValueOwnership ownership, string id)
        {
            if (!plan.TryGetWritable(ownership, id, out _) && plan.TryGet(ownership, id, out MemberValue? authored))
                plan.Set(ownership, client.CloneRowForWrite(authored!), silent: true);
        }

        // An assigned value replaces the slot's row at the same id, so the
        // previous value's owned rows are released.
        // An entry of a collection the batch holds pending is placed from it:
        // no committed row places that collection yet.
        // releasedBox is what PrepareReplacedBox returned before next was made.
        private static void StoreReplacedRow(NeoWritePlan plan, NeoClient client,
            NeoValueOwnership ownership, MemberValue next, JsonMember? member, NSGetterEvaluator.Context ctx,
            Action? releasedBox, NeoWriteBatch.PendingCollection? pending = null)
        {
            NSGetterEvaluator.RetainClassAliases(plan, ctx, ownership, next.id, member);
            client.StageInPlaceReplacement(plan, ownership, next, member,
                beforeRemovals: member is ClassMember ? null
                    : removed => NSGetterEvaluator.RetainRemovedOwnedAliases(plan, ctx, ownership, removed));
            NSGetterEvaluator.AfterHeldCommit(plan, releasedBox);
            // A Lookup row stores selections, never a type (P127 §12.1).
            if (member is not LookupMember)
            {
                if (pending is not null)
                    PlaceEntry(plan.HeldBy!, pending, next.id);
                else
                    NeoTypeSources.PlaceReplaced(client, plan, ownership, next, member);
            }
            plan.AfterCommit(() => NSGetterEvaluator.RefreshCachedRowAfterWrite(next, ctx, ownership));
        }

        /// <summary>
        /// Places entry <paramref name="entryId"/>, which a mutation created
        /// or imported, from <paramref name="collection"/>'s placement (P127
        /// §12.1). The pending row needn't hold the entry yet.
        /// </summary>
        private static void PlaceEntry(NeoWriteBatch batch, NeoWriteBatch.PendingCollection collection, string entryId)
        {
            if (batch.Plan.Resolve(entryId) is not (ObjectMemberValue or ArrayMemberValue))
                return;
            batch.ResolveMembers(collection);
            MemberValue row = collection.Row;
            // An ownerless collection's entries carry their own type.
            if (collection.CollectionMember is not JsonMember member)
                NeoTypeSources.PlaceOwnerless(batch.Plan.Client, batch.Plan, entryId);
            else
                NeoTypeSources.PlaceCreatedUnder(batch.Plan.Client, batch.Plan, row.id, row, member, entryId);
        }

        /// <summary>
        /// P75. Where a replayed constructor puts a class value it adds to a
        /// collection: back in its own row when the replaying instance already
        /// owns it, otherwise null for an ordinary import.
        /// </summary>
        private static string? ReplayedDestination(NeoWritePlan plan, NeoClient client, string sourceValueId,
            string? slot = null)
            => plan.TryGetOwnership(sourceValueId, out NeoValueOwnership sourceOwnership)
                && client.IsReferenceOwnedByReplayingVirtualInstance(sourceOwnership, sourceValueId)
                && client.ClaimReplayPlacement(sourceValueId, slot)
                    ? sourceValueId
                    : null;

        /// <summary>
        /// P75. Where a replayed constructor's class field write puts a class
        /// value. A field of the replay root takes the value the stored
        /// instance holds at that key. A field of any other row, as a nested
        /// constructor's, takes the value's own row when the replaying instance
        /// already owns it, as a replayed list or dictionary write does. Either
        /// placement happens once per replay; a second one elsewhere imports
        /// as an ordinary attachment and is refused.
        /// </summary>
        private static string? ReplayedFieldDestination(NeoWritePlan plan, NeoClient client,
            string parentRowId, string key, string? currentId, string referenceId)
            => client.IsStoredReplayRoot(parentRowId) || (currentId is not null && currentId == referenceId)
                ? client.StoredReplayDestinationValueId(parentRowId, key, currentId, referenceId)
                : ReplayedDestination(plan, client, referenceId, NeoClient.ReplaySlot(parentRowId, key)) ?? currentId;

        /// <param name="destinationParentId">The row that will hold the slot; null when the caller doesn't name it.</param>
        /// <param name="destinationKey">The field or dictionary key to name on an ownership refusal.</param>
        internal static string ImportClassValueReference(NeoWritePlan plan, NeoClient client,
            NeoValueOwnership ownership, string sourceValueId, NSGetterEvaluator.Context ctx,
            string? currentDestinationValueId = null, string? destinationParentId = null, string? destinationKey = null)
        {
            try
            {
                bool hadSourceOwnership = plan.TryGetOwnership(sourceValueId, out NeoValueOwnership sourceOwnership);
                string importedId = client.ImportValueReference(plan, ownership, sourceValueId,
                    out HashSet<string>? movedIds, currentDestinationValueId, destinationParentId: destinationParentId, requestedSlot: (destinationParentId, destinationKey));
                if (movedIds is not null && hadSourceOwnership)
                {
                    void Retarget(NeoValueOwnership from, NeoValueOwnership to)
                    {
                        if (sourceOwnership == client.PersistedOwnership && ownership == NeoValueOwnership.Session)
                        {
                            var scratch = new List<object>();
                            foreach (string id in movedIds)
                                NSGetterEvaluator.RetargetCachedRowAfterShadow(ctx, null, from, id, to, id, scratch);
                        }
                        else
                            NSGetterEvaluator.RetargetCachedRowsAfterMove(ctx, from, to, movedIds);
                    }
                    NSGetterEvaluator.AfterHeldCommit(plan, () => Retarget(sourceOwnership, ownership));
                    plan.HeldBy?.OnRollback(() => Retarget(ownership, sourceOwnership));
                }
                return importedId;
            }
            catch (InvalidOperationException ex)
            {
                throw new NSGetterRuntimeError(ex.Message, ex);
            }
        }

        /// <summary>
        /// Assigns a Class value to a static record's stamped leaf exactly as
        /// the generated setter does: the imported graph's root replaces the
        /// leaf at its own id in the leaf's writable store, and the authored
        /// record is never cloned. A moved source's aliases, the object that
        /// held it and its C# views retarget to the leaf, so a local or view
        /// that held the value then reads and writes the leaf.
        /// </summary>
        private static void ShadowClassValueReference(NeoWritePlan plan, NeoClient client,
            NeoValueOwnership ownership, object? value, string sourceValueId, MemberValue existing,
            JsonMember member, NSGetterEvaluator.Context ctx)
        {
            bool hadSourceOwnership = plan.TryGetOwnership(sourceValueId, out NeoValueOwnership sourceOwnership);
            // The view registered for the source row; the move removes the row it is keyed by.
            NeoGeneratedClassValue? sourceView = null;
            if (hadSourceOwnership
                && client.TryGetValue(sourceOwnership, sourceValueId, out MemberValue? sourceRow)
                && sourceRow is ObjectMemberValue sourceObject
                && NeoGeneratedTypesSupport.ResolveClassValueClassId(client, sourceValueId, sourceObject) is { } classId)
            {
                client.TryGetGeneratedClassValue(
                    NeoGeneratedTypesSupport.UnplacedClassMemberId(classId),
                    sourceValueId,
                    sourceOwnership,
                    out sourceView);
            }
            NeoShadowImport shadowed;
            HashSet<string>? movedIds;
            try
            {
                shadowed = client.StageShadowImport(plan, ownership, sourceValueId, existing, member, out movedIds,
                    () => NSGetterEvaluator.RetainClassAliases(plan, ctx, ownership, existing.id, member));
            }
            catch (InvalidOperationException ex)
            {
                throw new NSGetterRuntimeError(ex.Message, ex);
            }
            if (shadowed == NeoShadowImport.Unchanged)
                return;
            NeoTypeSources.PlaceCreated(client, plan, ownership, existing.id);
            if (shadowed == NeoShadowImport.Moved && hadSourceOwnership)
            {
                string leafId = existing.id;
                Action retarget = () =>
                {
                    if (movedIds is not null)
                        NSGetterEvaluator.RetargetCachedRowsAfterMove(ctx, sourceOwnership, ownership, movedIds);
                    NeoScriptObject? moved = NSGetterEvaluator.RetargetCachedRowAfterShadow(
                        ctx, value, sourceOwnership, sourceValueId, ownership, leafId);
                    // Every C# view of the value retargets as the generated setter's does.
                    NeoGeneratedClassValue? assignedView = value as NeoGeneratedClassValue;
                    NeoValueWritePayload.RetargetMovedView(client, sourceView, member, leafId, ownership);
                    if (!ReferenceEquals(assignedView, sourceView))
                        NeoValueWritePayload.RetargetMovedView(client, assignedView, member, leafId, ownership);
                    if (moved?.view is { } movedView
                        && !ReferenceEquals(movedView, sourceView)
                        && !ReferenceEquals(movedView, assignedView))
                    {
                        NeoValueWritePayload.RetargetMovedView(client, movedView, member, leafId, ownership);
                    }
                };
                NSGetterEvaluator.AfterHeldCommit(plan, retarget);
            }
            if (plan.Resolve(ownership, existing.id) is { } shadow)
                plan.AfterCommit(() => NSGetterEvaluator.RefreshCachedRowAfterWrite(shadow, ctx, ownership));
        }

        private sealed class NeoRowWriteTarget : NeoResolvedWriteTarget
        {
            private readonly string rowId;
            private readonly TypeInfo typeInfo;
            private readonly NeoValueOwnership ownership;

            public NeoRowWriteTarget(string rowId, TypeInfo typeInfo, NeoValueOwnership ownership)
            {
                this.rowId = rowId;
                this.typeInfo = typeInfo;
                this.ownership = ownership;
            }

            public override object? ReadCurrentValue(
                NeoClient client,
                NSGetterEvaluator.Context ctx)
            {
                string writableRowId = EnsureWritableRow(client, rowId, ownership);
                if (!client.TryGetValue(ownership, writableRowId, out MemberValue? row))
                {
                    throw new NSGetterRuntimeError($"Missing target row '{writableRowId}'.");
                }
                return ReadRowValue(row);
            }

            public override void Write(
                NeoClient client,
                object? value,
                NSGetterEvaluator.Context ctx)
            {
                PrepareWrite(client, plan =>
                {
                    string writableRowId = PrepareWritableRow(plan, client, rowId, ownership);
                    if (!client.TryGetValue(ownership, writableRowId, out MemberValue? existing))
                    {
                        throw new NSGetterRuntimeError($"Missing target row '{writableRowId}'.");
                    }
                    JsonMember member = RowMember(client, writableRowId, typeInfo);
                    Action? releasedBox = NSGetterEvaluator.PrepareReplacedBox(existing, value, ctx, ownership, plan.HeldBy);
                    var next = CreateValueRow(
                        plan, client,
                        ownership,
                        member,
                        value,
                        writableRowId,
                        existing.createdAt,
                        NeoTimestamp.Now(),
                        ctx);
                    next.classId = next.valueType is null ? existing.classId : null;
                    StoreReplacedRow(plan, client, ownership, next, member, ctx, releasedBox);
                });
            }
        }

        private sealed class NeoStaticMemberWriteTarget : NeoResolvedWriteTarget
        {
            private readonly NeoStaticBinding binding;
            private readonly TypeInfo typeInfo;

            public NeoStaticMemberWriteTarget(
                NeoStaticBinding binding,
                TypeInfo typeInfo)
            {
                this.binding = binding;
                this.typeInfo = typeInfo;
            }

            public override object? ReadCurrentValue(
                NeoClient client,
                NSGetterEvaluator.Context ctx)
            {
                string? valueId = binding.ValueId;
                if (valueId is null)
                    return null;
                if (!client.TryGetOverlaidValue(
                        binding.Ownership,
                        valueId,
                        out MemberValue? row))
                {
                    throw new NSGetterRuntimeError(
                        $"Static member '{binding.MemberId}' is bound to missing value '{valueId}'.");
                }
                return ReadRowValue(row);
            }

            public override void Write(
                NeoClient client,
                object? value,
                NSGetterEvaluator.Context ctx)
            {
                if (IsScalar(binding, typeInfo))
                {
                    WriteScalar(binding, client, value, ctx);
                    return;
                }
                try
                {
                    if (WriteStructured(client, value, ctx))
                        RefreshWritten(binding, client, ctx);
                }
                catch (InvalidOperationException error)
                {
                    throw new NSGetterRuntimeError(error.Message, error);
                }
            }

            /// <summary>
            /// A scalar static takes none of WriteStructured's reference,
            /// collection or box paths, nor its closures, so it needs no target.
            /// </summary>
            internal static bool IsScalar(NeoStaticBinding binding, TypeInfo typeInfo) =>
                typeInfo.type != MemberKind.Class
                && binding.Member is not (ClassMember or ObjectMember or ListMember or DictionaryMember or TupleMember);

            /// <summary>Writes a static <see cref="IsScalar"/> admitted.</summary>
            internal static void WriteScalar(NeoStaticBinding binding, NeoClient client, object? value, NSGetterEvaluator.Context ctx)
            {
                try
                {
                    binding.SetValue(NeoValueWritePayload.FromValue(
                        value is INeoValuePayloadProvider provider ? provider.ToNeoValuePayload() : value));
                    RefreshWritten(binding, client, ctx);
                }
                catch (InvalidOperationException error)
                {
                    throw new NSGetterRuntimeError(error.Message, error);
                }
            }

            private static void RefreshWritten(NeoStaticBinding binding, NeoClient client, NSGetterEvaluator.Context ctx)
            {
                if (binding.ValueId is string updatedId
                    && client.TryGetOverlaidValue(
                        binding.Ownership,
                        updatedId,
                        out MemberValue? updatedRow))
                {
                    NSGetterEvaluator.RefreshCachedRowAfterWrite(
                        updatedRow,
                        ctx,
                        binding.Ownership);
                }
            }

            private Action? ReleasedBox(NeoClient client, object? value, NSGetterEvaluator.Context ctx) =>
                binding.ValueId is { } id && client.TryGetValue(binding.Ownership, id, out MemberValue? row)
                    ? NSGetterEvaluator.PrepareReplacedBox(row, value, ctx, binding.Ownership) : null;

            /// <summary>Returns false when the write refreshed its own cached rows.</summary>
            private bool WriteStructured(NeoClient client, object? value, NSGetterEvaluator.Context ctx)
            {
                client.CommitLetGoCollections(value, ctx);
                SlotWrite slotWrite = SlotWrite.Keep;
                string? sharedId = null;
                if (typeInfo.type == MemberKind.Class || binding.Member is ObjectMember && TakesObjectByReference(value, ctx))
                {
                    string? valueId = FindValueId(value, ctx);
                    NeoValueOwnership sourceOwnership = default;
                    bool hadSourceOwnership = valueId is not null
                        && client.TryGetValueOwnership(
                            valueId,
                            out sourceOwnership);
                    NeoValueWritePayload? payload = valueId is null
                        ? NeoValueWritePayload.FromValue(null)
                        : NeoValueWritePayload.FromValueReference(
                            valueId,
                            value as INeoValueReference);
                    string? previousId = binding.ValueId;
                    Action? releasedBox = ReleasedBox(client, value, ctx);
                    binding.SetValue(payload, out HashSet<string>? movedIds);
                    releasedBox?.Invoke();
                    if (hadSourceOwnership && movedIds is not null)
                    {
                        NSGetterEvaluator.RetargetCachedRowsAfterMove(
                            ctx,
                            sourceOwnership,
                            binding.Ownership,
                            movedIds);
                    }
                    // P127 §8.1. The static let go of its row, which stays
                    // as the member's authored value and so still reads as
                    // placed. Its aliases keep its contents as a released
                    // row, as a field's do.
                    if (previousId is not null && previousId != binding.ValueId)
                    {
                        client.NoteReplacedStatic(previousId);
                        if (client.IsPlacedValue(binding.Ownership, previousId))
                            PrepareWrite(client, plan => NSGetterEvaluator.RetainClassAliases(
                                plan, ctx, binding.Ownership, previousId, binding.Member));
                    }
                }
                else if (binding.Member is ListMember or DictionaryMember or TupleMember
                    && (slotWrite = ResolveSlotWrite(client, binding.Member, value, binding.Ownership, $"static:{binding.MemberId}",
                        binding.ValueId, ctx, out sharedId)) == SlotWrite.Share)
                {
                    client.TryGetValueOwnership(sharedId!, out NeoValueOwnership sharedOwnership);
                    binding.SetValue(NeoValueWritePayload.FromValueReference(sharedId!, value as INeoValueReference), out HashSet<string>? movedIds);
                    if (movedIds is not null)
                        NSGetterEvaluator.RetargetCachedRowsAfterMove(ctx, sharedOwnership, binding.Ownership, movedIds);
                }
                else if (binding.Member is ListMember or DictionaryMember or TupleMember
                    && (value is not null || binding.ValueId is not null))
                {
                    bool released = slotWrite == SlotWrite.Release;
                    PrepareWrite(client, plan =>
                    {
                        string valueId = binding.ValueId ?? NSGetterEvaluator.StaticSlotId(binding.MemberId);
                        if (TryGetValueReferenceId(value, ctx, out string? sourceId) && sourceId == valueId)
                            return;
                        var member = binding.Member;
                        // A row the static lets go of keeps its contents for its other holder.
                        if (!released)
                            NSGetterEvaluator.PrepareAssignedCollectionAlias(plan, ctx, binding.Ownership, valueId, member, value);
                        // A collection a literal holds becomes its entry's row, as a field's does.
                        string? replacing = released ? null : valueId;
                        Action? releasedBox = released ? null : ReleasedBox(client, value, ctx);
                        object? payload = NeoGeneratedTypesSupport.MaterializeCollectionAssignment(
                            client, member, value, binding.Ownership, ctx, plan, binding.GenericEnvironment,
                            NeoGeneratedTypesSupport.CollectionInsertion.Assignment(member, plan, ctx, binding.Ownership, replacing),
                            currentDestinationValueId: replacing);
                        string updatedId = binding.PreparePayload(plan, payload,
                            removed => NSGetterEvaluator.RetainRemovedOwnedAliases(plan, ctx, binding.Ownership, removed),
                            freshRow: released);
                        NSGetterEvaluator.AfterHeldCommit(plan, releasedBox);
                        plan.AfterCommit(() =>
                        {
                            if (client.TryGetOverlaidValue(binding.Ownership, updatedId, out MemberValue? updatedRow))
                                NSGetterEvaluator.RefreshCachedRowAfterWrite(updatedRow, ctx, binding.Ownership);
                        });
                    });
                    return false;
                }
                else
                {
                    // P127 §1.3. A box stores its payload beside its held type.
                    if ((binding.Member is ObjectMember && value is NeoBox or NeoTypeValue or CultureInfo or NumberFormatInfo or NSGetterEvaluator.NeoBuiltInComparer)
                        || (binding.Member is ClassMember { DeclaredInterfaceId: not null } && value is NeoBox or string or NeoTypeValue or CultureInfo or NumberFormatInfo or NSGetterEvaluator.NeoBuiltInComparer))
                    {
                        if (binding.Member is ClassMember)
                            RequireStoredInterfaceValue(NeoNSFunctionRuntime.TypeInfoFromBindingMember(
                                client, binding.Member, binding.GenericEnvironment ?? NeoGenericResolution.EmptyEnv, new HashSet<string>()), value, ctx, binding.Member.name);
                        var objectSlot = binding.Member as ObjectMember ?? new ObjectMember { id = binding.MemberId, name = binding.Member.name, kind = MemberKind.Object };
                        PrepareWrite(client, plan =>
                        {
                            string id = binding.PayloadValueId ?? NSGetterEvaluator.StaticSlotId(binding.MemberId);
                            Action? releasedBox = ReleasedBox(client, value, ctx);
                            NeoValuePayload boxed = NeoGeneratedTypesSupport.EvaluatorObjectPayload(client, objectSlot, binding.Ownership, value!, ctx, id, plan);
                            binding.PreparePayload(plan, boxed,
                                removed => NSGetterEvaluator.RetainRemovedOwnedAliases(plan, ctx, binding.Ownership, removed));
                            NSGetterEvaluator.AfterHeldCommit(plan, releasedBox);
                        });
                        return false;
                    }
                    object? payload = value is INeoValuePayloadProvider provider
                        ? provider.ToNeoValuePayload()
                        : value;
                    // A scalar over a boxed collection lets the class values it held go,
                    // as the same write to a field does.
                    if (binding.Member is ObjectMember && payload is not null && binding.ValueId is not null)
                    {
                        var written = NeoValueWritePayload.FromValue(payload);
                        client.RequireStoredValue(binding.Member, written);
                        client.RequireNoGenericStaticTargets(binding.Member, null, binding.Member.name, written);
                        Action? releasedBox = ReleasedBox(client, value, ctx);
                        PrepareWrite(client, plan => binding.PreparePayload(plan, payload,
                            removed => NSGetterEvaluator.RetainRemovedOwnedAliases(plan, ctx, binding.Ownership, removed)));
                        releasedBox?.Invoke();
                    }
                    else
                        binding.SetValue(NeoValueWritePayload.FromValue(payload));
                }
                return true;
            }
        }

        /// <summary>Lets a disposed client's schema go from the pooled write target.</summary>
        internal static void DropPooledWriteTarget() => NeoClassMemberWriteTarget.DropPooled();

        private sealed class NeoClassMemberWriteTarget : NeoResolvedWriteTarget, INeoPlanCallback
        {
            // An assignment writes through its target before it continues,
            // so one target serves every assignment but one that re-enters
            // NeoScript and assigns again: that finds it in use and
            // allocates. Unlocked, like the IR's other caches: evaluation is
            // single-threaded.
            private static NeoClassMemberWriteTarget? pooled;
            private bool inUse;
            private string parentRowId;
            private string key;
            private JsonMember member;
            private NeoValueOwnership ownership;
            private NeoValueOwnership parentOwnership;
            private IReadOnlyDictionary<string, NeoGenericEnvEntry>? targetEnv;
            // The parent row's node, so the leaf write reads it without an id lookup.
            private NeoValueNode? parentNode;
            // The node of the child the last bound-child read found, handed
            // to the leaf store. It starts as the node the receiver's own
            // read of this member remembered.
            private NeoValueNode? childNode;
            // The id an unbound slot's row is created at, set for one write.
            internal string? unboundChildId;
            // The row and context of a plan-free replacement, while it commits.
            private MemberValue? committedRow;
            private NSGetterEvaluator.Context? committedContext;

            public NeoClassMemberWriteTarget(
                string parentRowId,
                string key,
                JsonMember member,
                NeoValueOwnership ownership,
                NeoValueOwnership? parentOwnership = null,
                NeoValueNode? parentNode = null,
                NeoValueNode? childNode = null,
                IReadOnlyDictionary<string, NeoGenericEnvEntry>? targetEnv = null)
            {
                this.targetEnv = targetEnv;
                this.parentRowId = parentRowId;
                this.key = key;
                this.member = member;
                this.ownership = ownership;
                this.parentOwnership = parentOwnership ?? ownership;
                this.parentNode = parentNode;
                this.childNode = childNode;
            }

            /// <summary>The pooled target, bound to this write; <see cref="Release"/> returns it.</summary>
            internal static NeoClassMemberWriteTarget Rent(
                string parentRowId,
                string key,
                JsonMember member,
                NeoValueOwnership ownership,
                NeoValueOwnership parentOwnership,
                NeoValueNode? parentNode,
                NeoValueNode? childNode,
                IReadOnlyDictionary<string, NeoGenericEnvEntry>? targetEnv)
            {
                NeoClassMemberWriteTarget? target = pooled;
                if (target is null || target.inUse)
                {
                    target = new NeoClassMemberWriteTarget(
                        parentRowId, key, member, ownership, parentOwnership, parentNode, childNode, targetEnv);
                    pooled ??= target;
                }
                else
                {
                    // A repeat assignment binds the ids and member the target
                    // kept, and skipping those stores skips their write
                    // barriers. Release cleared the nodes.
                    if (!ReferenceEquals(target.parentRowId, parentRowId))
                        target.parentRowId = parentRowId;
                    if (!ReferenceEquals(target.key, key))
                        target.key = key;
                    if (!ReferenceEquals(target.member, member))
                        target.member = member;
                    target.ownership = ownership;
                    target.parentOwnership = parentOwnership;
                    target.targetEnv = targetEnv;
                    if (parentNode is not null)
                        target.parentNode = parentNode;
                    if (childNode is not null)
                        target.childNode = childNode;
                }
                target.inUse = true;
                return target;
            }

            /// <summary>
            /// Ends a rented write. Clearing the nodes keeps a disposed
            /// client's rows unreachable from the pool, and constant null
            /// stores pay no write barrier. The schema member it keeps reaches
            /// its client's IR site caches, so <see cref="DropPooled"/> lets
            /// it go when a client is disposed.
            /// </summary>
            internal void Release()
            {
                parentNode = null;
                childNode = null;
                unboundChildId = null;
                targetEnv = null;
                inUse = false;
            }

            internal static void DropPooled() => pooled = null;

            /// <summary>
            /// P75: the row bound to <see cref="key"/> on the parent, resolved
            /// the way every other member path resolves it — the stored body
            /// first, then the deterministic virtual child id.
            ///
            /// <para>A collapse-stamped root stores only the members that
            /// differ from its construction, so an untouched member is absent
            /// from the body and lives only in the instance index. Consulting
            /// the body alone makes such a member read as null and write to a
            /// freshly minted random id — two different ids for the one logical
            /// member, where the web has one.</para>
            /// </summary>
            // A scalar assignment to a bound child of a parent the store
            // already holds replaces that child in place. Anything else
            // (first write under an authored root, class references,
            // collections, payload rows) prepares a plan below.
            private bool TryWriteLeaf(NeoClient client, object? value, NSGetterEvaluator.Context ctx)
            {
                if (member is not (BoolMember or IntMember or FloatMember or StringMember or EnumMember
                        or Vector2Member or Vector2IntMember or Vector3Member or Vector3IntMember or ColorMember
                        or SpriteMember or AudioMember)
                    || value is NeoValuePayload or INeoValuePayloadProvider
                    || !TryGetParent(client, out ObjectMemberValue? parent, allowVirtual: member is IntMember or FloatMember or BoolMember)
                    || !TryResolveBoundChild(client, parentRowId, parent, out string existingId, out MemberValue? existing, out MemberValue? stored)
                    || existing is null
                    || SharesStringRoot(client, existingId))
                    return false;
                client.RequireStoredValue(member, value, script: true);
                // A matching stored field can skip its write. An inherited
                // default still needs a pin.
                if (stored != null && MemberValueFactory.MatchesLeaf(member, value, stored))
                    return true;
                var replaced = ReplacementLeaf(member, value, existingId, existing);
                // An object's Position and a tile's Cell carry grid
                // invariants; the placement API keeps the grid indexes current
                // and falls through to the plain leaf write for every other
                // member.
                // ReadPrivateDefault can supply a scalar without binding a
                // node. Probing it as stored would create a node and invalidate
                // the sparse read used to pin it below.
                if (stored is null && (childNode == null || existing is NumberMemberValue)
                    || !client.TryWritePlacement(ownership, parent, key, replaced, member, childNode))
                {
                    // A first write to a virtual scalar must pin the value,
                    // even when it equals the default. Reuse the checked row:
                    // scalars have neither owned children nor collection aliases.
                    if (stored != null || !NeoClient.IsPlainScalar(existing) || !NeoClient.IsPlainScalar(replaced)
                        || parentOwnership == NeoValueOwnership.Asset || client.IsSharedValue(existingId)
                        || childNode != null && (!childNode.live || !ReferenceEquals(childNode.virtualRow, existing))
                        || client.PendingScriptWrites is { } held && (held.Touches(existingId, childNode) || held.Touches(parentRowId, parentNode)))
                        return false;
                    if (ownership == NeoValueOwnership.Save && parentOwnership == ownership
                        && existing.GetType() == replaced.GetType()
                        && targetEnv == null && client.TryPinScalar(childNode, parentRowId, replaced))
                        return true;
                    using var immediate = new NeoWritePlan.Immediate(client);
                    var plan = immediate.Plan;
                    using (client.ReadCandidate(plan))
                    {
                        EnsureWritableRow(client, parentRowId, parentOwnership);
                        client.RequireStoredValue(member, value, script: true, environment: targetEnv);
                        client.StageInPlaceReplacement(plan, ownership, replaced, member);
                        NeoTypeSources.PlaceReplaced(client, plan, ownership, replaced, member);
                    }
                    plan.Commit();
                    return true;
                }
                // Scalar reads bypass the row cache, and the write that made
                // the row scalar refreshed whatever an earlier shape left, so
                // a scalar replacing a scalar has nothing to patch.
                if (!IsScalarRow(existing) || !IsScalarRow(replaced))
                    NSGetterEvaluator.RefreshCachedRowAfterWrite(replaced, ctx, ownership);
                return true;
            }

            private bool SharesStringRoot(NeoClient client, string valueId) =>
                member.kind == MemberKind.String
                && client.HasMemberRoot(ownership, valueId);

            private static bool IsScalarRow(MemberValue row) =>
                row is NumberMemberValue or BoolMemberValue or NullMemberValue;

            // A non-Asset parent must be one its own store holds.
            private bool TryGetParent(NeoClient client, [NotNullWhen(true)] out ObjectMemberValue? parent, bool allowVirtual = false)
            {
                if (allowVirtual && parentNode == null && client.ReadPrivateDefault(parentOwnership, parentRowId) is ObjectMemberValue record)
                {
                    parent = record;
                    return true;
                }
                parent = (parentOwnership == NeoValueOwnership.Asset
                    ? client.ReadValue(parentOwnership, parentRowId, ref parentNode)
                    : client.ReadWritableValue(parentOwnership, parentRowId, ref parentNode)) as ObjectMemberValue;
                // A pinned scalar writes its own stable id, even when its parent
                // is still a sparse constructor default in the same store.
                if (allowVirtual && parent is null && parentNode is { live: true, virtualRow: ObjectMemberValue sparse }
                    && parentNode.virtualOwnership == parentOwnership && client.CanReuseRow(parentNode)
                    && ReferenceEquals(client.ReadValue(parentOwnership, parentRowId, ref parentNode), sparse)
                    && client.TryGetValueOwnership(parentRowId, out var actual) && actual == parentOwnership)
                    parent = sparse;
                return parent is not null;
            }

            /// <param name="storedChild">The bound child's row in its own store, or null when it only inherits one.</param>
            private bool TryResolveBoundChild(
                NeoClient client,
                string resolvedParentRowId,
                ObjectMemberValue parent,
                out string boundChildId,
                out MemberValue? boundChild,
                out MemberValue? storedChild)
            {
                boundChildId = string.Empty;
                if (parent.StoredFieldId(key) is { } bodyChildId
                    && TryReadChild(client, bodyChildId, out boundChild, out storedChild))
                {
                    boundChildId = bodyChildId;
                    return true;
                }
                if (client.TryGetVirtualClassChildValueId(
                        resolvedParentRowId,
                        key,
                        out string? virtualChildId)
                    && TryReadChild(client, virtualChildId!, out boundChild, out storedChild))
                {
                    boundChildId = virtualChildId!;
                    return true;
                }
                boundChild = null;
                storedChild = null;
                return false;
            }

            // A read answers with the row the child's own store holds when
            // there is one, and both reads share one node lookup.
            private bool TryReadChild(
                NeoClient client,
                string childId,
                out MemberValue? child,
                out MemberValue? storedChild)
            {
                // A node is only ever handed on for its own id.
                if (childNode is not null && childNode.id != childId)
                    childNode = null;
                if (childNode == null && client.ReadPrivateDefault(ownership, childId) is { } sparse)
                {
                    storedChild = null;
                    child = sparse;
                    return true;
                }
                storedChild = ownership == NeoValueOwnership.Asset ? null : client.ReadOwnRow(ownership, childId, ref childNode);
                child = storedChild ?? client.ReadValue(ownership, childId, ref childNode);
                return child is not null;
            }

            public override object? ReadCurrentValue(
                NeoClient client,
                NSGetterEvaluator.Context ctx)
            {
                if (!client.TryGetValue(parentOwnership, parentRowId, out ObjectMemberValue? parent)
                    || !TryResolveBoundChild(
                        client,
                        parentRowId,
                        parent,
                        out _,
                        out MemberValue? child,
                        out _)
                    || child is null)
                {
                    return null;
                }
                return ReadRowValue(child);
            }

            public override void Write(
                NeoClient client,
                object? value,
                NSGetterEvaluator.Context ctx)
            {
                if (TryWriteLeaf(client, value, ctx) || TryReplaceStoredLeaf(client, value, ctx))
                    return;
                WriteThroughPlan(client, value, ctx);
            }

            // A number, bool or string over a bound child its store holds,
            // under a parent that store does not hold (a virtual or authored
            // one), is the only row WriteThroughPlan would stage. This
            // commits it as that plan would, without building the plan.
            private bool TryReplaceStoredLeaf(NeoClient client, object? value, NSGetterEvaluator.Context ctx)
            {
                if (member is not (BoolMember or IntMember or FloatMember or StringMember)
                    || value is null or NeoValuePayload or INeoValuePayloadProvider
                    || parentOwnership == NeoValueOwnership.Asset)
                    return false;
                long baseRevision = client.WriteRevision;
                // The plan reports a parent of another store, a missing
                // parent and a shared row it lets go of.
                if (!client.TryGetValueOwnership(parentRowId, out NeoValueOwnership parentStore)
                    || parentStore != parentOwnership
                    || !client.TryGetValue(parentOwnership, parentRowId, out ObjectMemberValue? parent)
                    || !TryResolveBoundChild(client, parentRowId, parent, out string existingId, out MemberValue? existing, out MemberValue? stored)
                    || existing is null
                    // A stored type source places the replacement through the plan.
                    || stored is not { typeSource: null }
                    || client.IsSharedValue(existingId)
                    || SharesStringRoot(client, existingId))
                    return false;
                client.RequireStoredValue(member, value, script: true);
                client.RequireStoredValue(member, value, script: true, environment: targetEnv);
                MemberValue replaced = ReplacementLeaf(member, value, existingId, existing);
                if (IsScalarRow(existing) && IsScalarRow(replaced))
                    return client.TryReplaceStoredLeaf(ownership, replaced, member, baseRevision);
                committedRow = replaced;
                committedContext = ctx;
                try
                {
                    return client.TryReplaceStoredLeaf(ownership, replaced, member, baseRevision, this);
                }
                finally
                {
                    committedRow = null;
                    committedContext = null;
                }
            }

            // The commit callback of TryReplaceStoredLeaf, as the plan's is.
            void INeoPlanCallback.Run() =>
                NSGetterEvaluator.RefreshCachedRowAfterWrite(committedRow!, committedContext!, ownership);

            // Separate from Write so a leaf write never pays for this
            // method's plan closure.
            private void WriteThroughPlan(
                NeoClient client,
                object? value,
                NSGetterEvaluator.Context ctx)
            {
                // Importing across stores can read the former collection and commit
                // its removal. Let the held class rebind before taking its row id.
                if (client.HoldsScriptReleases && member is ClassMember or ObjectMember
                    && NSGetterEvaluator.FindRowReference(value, ctx, observe: false) is { } source
                    && source.ownership != ownership)
                    client.CommitRemovedScriptReference(source.ownership, source.valueId);
                if (member is ListMember or DictionaryMember)
                    NSGetterEvaluator.ObserveTransferredEntries(value, ctx);
                client.CommitLetGoCollections(value, ctx);
                PrepareWrite(client, plan =>
                {
                    if (parentOwnership != NeoValueOwnership.Asset)
                        EnsureWritableRow(client, parentRowId, parentOwnership);
                    if (!client.TryGetValue(parentOwnership, parentRowId, out ObjectMemberValue? parent))
                    {
                        throw new NSGetterRuntimeError($"Missing parent row '{parentRowId}'.");
                    }
                    // The parent is shadowed and rewritten only when its value
                    // map changes. A child replaced at its stable id leaves an
                    // authored parent unmaterialized, exactly as the generated
                    // setters do, so project defaults stay out of the save.
                    ObjectMemberValue? writableParent = null;
                    ObjectMemberValue WritableParent()
                    {
                        if (writableParent is not null)
                            return writableParent;
                        if (parentOwnership == NeoValueOwnership.Asset)
                            throw new NSGetterRuntimeError($"Cannot rebind '{key}' on an immutable parent.");
                        if (!client.HasWritableValue(parentOwnership, parentRowId))
                            PrepareWritableRow(plan, client, parentRowId, parentOwnership);
                        writableParent = (ObjectMemberValue)client.CloneRowForWrite(parent!);
                        writableParent.value ??= new Dictionary<string, string>();
                        return writableParent;
                    }
                    NeoTimestamp now = NeoTimestamp.Now();
                    // Reusing the entry's stable id below clone-on-writes it
                    // (a fresh row at the same id shadows the authored default),
                    // so no path pre-materialization is needed. On a P75 sparse
                    // root that stable id is the deterministic virtual child id:
                    // writing there materializes the one member being changed and
                    // leaves the rest of the root omitted, which is exactly the
                    // "every value is its own instance, changing one materializes
                    // that one" contract the web already implements.
                    bool bound = TryResolveBoundChild(
                            client,
                            parentRowId,
                            parent!,
                            out string existingId,
                            out MemberValue? existing,
                            out _)
                        && existing is not null;
                    if (bound && member is ListMember or DictionaryMember
                        && TryGetValueReferenceId(value, ctx, out string? sameCollectionId) && sameCollectionId == existingId)
                        return;
                    object? assignedCollection = value;
                    string? sharedId = null;
                    SlotWrite slotWrite = bound && parentOwnership != NeoValueOwnership.Asset
                        ? ResolveSlotWrite(client, member, value, ownership, parentRowId, existingId, ctx, out sharedId)
                        : SlotWrite.Keep;
                    if (slotWrite == SlotWrite.Share)
                    {
                        string importedId = ImportClassValueReference(plan, client, ownership, sharedId!, ctx,
                            destinationParentId: parentRowId, destinationKey: key);
                        ObjectMemberValue rebound = WritableParent();
                        rebound.value![key] = importedId;
                        rebound.updatedAt = now;
                        StoreWritableRow(plan, parentOwnership, rebound, ctx);
                        // The slot's earlier row is let go; its aliases keep its contents.
                        client.StageUnlinkedRemovals(plan, ownership, existingId, member,
                            () => NSGetterEvaluator.RetainCollectionAliases(plan, ctx, ownership, existingId, member));
                        plan.AfterCommit(() => NSGetterEvaluator.InvalidateCachedCollection(existingId, ownership, ctx));
                        return;
                    }
                    // The slot lets go of a row another slot or the parent's own
                    // construction holds, which keeps its contents, and writes a
                    // fresh row as an unbound slot does.
                    bool released = slotWrite == SlotWrite.Release
                        || (bound && SharesStringRoot(client, existingId))
                        || (bound && NeoClient.IsConstructorArgument(parent, existingId))
                        || (bound && member is ClassMember or ObjectMember && parentOwnership != NeoValueOwnership.Asset
                            && client.IsConstructorArgumentEntry(parent, existingId));
                    if (bound && !released)
                        NSGetterEvaluator.PrepareAssignedCollectionAlias(plan, ctx, ownership, existingId, member, assignedCollection, targetEnv);
                    // P112 §4.1. A collection slot that holds a row keeps it,
                    // so references to it survive; another row's contents are copied in.
                    if (bound
                        && member is ListMember or DictionaryMember
                        && value is not null
                        && TryGetValueReferenceId(value, ctx, out string? sourceId)
                        && sourceId != existingId)
                    {
                        value = NSGetterEvaluator.CopiedCollectionContents(value, ctx);
                    }
                    if (released)
                        bound = false;
                    // A collection a literal holds becomes its entry's row, so
                    // the caller's local and the entry stay one collection.
                    string? replacing = bound ? existingId : null;
                    Action? releasedBox = bound ? NSGetterEvaluator.PrepareReplacedBox(existing, value, ctx, ownership, plan.HeldBy) : null;
                    value = NeoGeneratedTypesSupport.MaterializeCollectionAssignment(client, member, value, ownership, ctx, plan, targetEnv,
                        NeoGeneratedTypesSupport.CollectionInsertion.Assignment(member, plan, ctx, ownership, replacing),
                        currentDestinationValueId: replacing, holderId: parentRowId);
                    if (bound)
                    {
                        if (TryGetClassValueReferenceId(
                                value,
                                MemberKindInfo(member),
                                ctx,
                                out string? referenceId))
                        {
                            RequireInterfaceSlotAdmits(client, member, referenceId!, parentRowId, key);
                            if (parentOwnership == NeoValueOwnership.Asset)
                            {
                                ShadowClassValueReference(plan, client, ownership, value, referenceId!, existing!, member, ctx);
                                return;
                            }
                            string importedId = ImportClassValueReference(
                                plan, client,
                                ownership,
                                referenceId!,
                                ctx,
                                ReplayedFieldDestination(plan, client, parentRowId, key, existingId, referenceId!),

                                parentRowId, key);
                            if (importedId == existingId)
                                return;
                            ObjectMemberValue rebound = WritableParent();
                            client.RestampAdoptedValue(plan, ownership, importedId, member, rebound, allocations: ctx.allocationTracker);
                            rebound.value![key] = importedId;
                            plan.AfterCommit(() => ctx.allocationTracker.RegisterConstructedParent(
                                importedId,
                                parentRowId));
                            rebound.updatedAt = now;
                            StoreWritableRow(plan, parentOwnership, rebound, ctx);
                            NeoTypeSources.PlaceCreated(client, plan, ownership, importedId);
                            // Constructor inputs and other roots may still keep
                            // the old graph alive. Retain aliases only if unlinking
                            // actually releases rows.
                            client.StageUnlinkedRemovals(plan, ownership, existingId, member,
                                () => NSGetterEvaluator.RetainClassAliases(plan, ctx, ownership, existingId, member));
                            NSGetterEvaluator.AfterHeldCommit(plan, releasedBox);
                            return;
                        }
                        if (member is ListMember listMember && client.IsUnorderedList(listMember))
                        {
                            object? payload = value is INeoValuePayloadProvider provider
                                ? provider.ToNeoValuePayload() : value;
                            client.StageWritablePayloadRows(plan, ownership, payload);
                            var list = (NeoMemberListWritable)NeoMember.CreateWritable(
                                client, listMember, existingId, ownership);
                            list.PrepareAssignSerialized(plan, NeoValueWritePayload.FromValue(
                                payload is NeoValuePayload wrapped ? wrapped.value : payload));
                            plan.AfterCommit(() => NSGetterEvaluator.InvalidateCachedCollection(existingId, ownership, ctx));
                            return;
                        }
                        var replaced = CreateValueRow(plan, client, ownership, member, value, existingId, existing!.createdAt, now, ctx, targetEnv);
                        replaced.classId = replaced.valueType is null ? existing.classId : null;
                        StoreReplacedRow(plan, client, ownership, replaced, member, ctx, releasedBox);
                        return;
                    }
                    if (parentOwnership == NeoValueOwnership.Asset)
                        throw new NSGetterRuntimeError($"Cannot bind missing member '{key}' on an immutable parent.");
                    ObjectMemberValue linked = WritableParent();
                    if (TryGetClassValueReferenceId(
                            value,
                            MemberKindInfo(member),
                            ctx,
                            out string? linkedReferenceId))
                    {
                        RequireInterfaceSlotAdmits(client, member, linkedReferenceId!, parentRowId, key);
                        linked.value![key] = ImportClassValueReference(
                            plan, client,
                            ownership,
                            linkedReferenceId!,
                            ctx,
                            ReplayedFieldDestination(plan, client, parentRowId, key, null, linkedReferenceId!),

                            parentRowId, key);
                        client.RestampAdoptedValue(plan, ownership, linked.value[key], member, linked, allocations: ctx.allocationTracker);
                        plan.AfterCommit(() => ctx.allocationTracker.RegisterConstructedParent(
                            linked.value[key],
                            parentRowId));
                    }
                    else
                    {
                        var childId = (released ? null : unboundChildId) ?? NeoGeneratedTypesSupport.NewRowId();
                        NSGetterEvaluator.PrepareAssignedCollectionAlias(plan, ctx, ownership, childId, member, assignedCollection, targetEnv);
                        var next = CreateValueRow(plan, client, ownership, member, value, childId, now, now, ctx, targetEnv);
                        StoreWritableRow(plan, ownership, next, ctx);
                        linked.value![key] = childId;
                    }
                    linked.updatedAt = now;
                    StoreWritableRow(plan, parentOwnership, linked, ctx);
                    NeoTypeSources.PlaceCreated(client, plan, ownership, linked.value[key]);
                });
            }
        }

        /// <summary>
        /// P42 §1.2 and §3. Write target for one <b>field</b> of a structured
        /// leaf — <c>Sprite.fileId</c>, <c>Sprite.sliceIndex</c>,
        /// <c>Position.y</c>, <c>Tint.a</c>.
        ///
        /// <para>The leaf stays the storage unit. Descending into it is
        /// addressing, not granularity: this reads the leaf's current value,
        /// replaces the one named field, and writes the whole row back through
        /// the ordinary write path. Sibling fields are copied from whatever the
        /// row holds <b>right now</b>, which is what lets a clip and game code
        /// own different components of the same vector (§1.4).</para>
        ///
        /// <para>The field table itself lives in
        /// <see cref="NeoAnimationLeafFields"/> — the same P42 §1.1 table the
        /// animation override path validates against, consulted here so the
        /// two write paths cannot drift on which keys exist per kind.</para>
        /// </summary>
        private sealed class NeoStructuredLeafFieldWriteTarget : NeoResolvedWriteTarget
        {
            // Only immediate assignments lend their target. A nested assignment
            // sees an empty slot, and retained references always own a target.
            [ThreadStatic]
            private static NeoStructuredLeafFieldWriteTarget? spare;

            private string rowId = null!;
            private string field = null!;
            private TypeInfo fieldType = null!;
            private NeoValueOwnership ownership;

            // Immediate assignment has already read and checked this row.
            // A retained target must resolve it again when the alias is used.
            private MemberValue? resolved;
            private NeoValueNode? resolvedNode;

            internal static NeoStructuredLeafFieldWriteTarget Create(
                string rowId,
                string field,
                TypeInfo fieldType,
                NeoValueOwnership ownership,
                bool rent,
                MemberValue? resolved = null,
                NeoValueNode? node = null)
            {
                var target = rent ? spare : null;
                if (target != null)
                    spare = null;
                target ??= new NeoStructuredLeafFieldWriteTarget();
                target.rowId = rowId;
                target.field = field;
                target.fieldType = fieldType;
                target.ownership = ownership;
                target.resolved = resolved;
                target.resolvedNode = node;
                return target;
            }

            internal void Release()
            {
                rowId = field = null!;
                fieldType = null!;
                resolved = null;
                resolvedNode = null;
                spare = this;
            }

            /// <summary>
            /// The four stored-row types that carry a P42 §1.1 field surface.
            /// <c>FileMemberValue</c> is deliberately absent: an Audio or File
            /// value is a <c>fileId</c> and nothing else, and §"Non-goals"
            /// keeps it that way.
            /// </summary>
            internal static bool IsStructuredLeafRow(MemberValue row)
            {
                return row is SpriteMemberValue
                    || row is Vector2MemberValue
                    || row is Vector3MemberValue
                    || row is ColorMemberValue;
            }

            public override object? ReadCurrentValue(
                NeoClient client,
                NSGetterEvaluator.Context ctx)
            {
                if (!client.TryGetValue(ownership, rowId, out MemberValue? row))
                {
                    return null;
                }
                return ReadField(row);
            }

            public override void Write(
                NeoClient client,
                object? value,
                NSGetterEvaluator.Context ctx)
            {
                if (!TryWriteLeaf(client, value, ctx))
                    WriteThroughPlan(client, value, ctx);
            }

            private void WriteThroughPlan(NeoClient client, object? value, NSGetterEvaluator.Context ctx)
            {
                PrepareWrite(client, plan =>
                {
                    string writableRowId = PrepareWritableRow(plan, client, rowId, ownership);
                    if (!client.TryGetValue(ownership, writableRowId, out MemberValue? row))
                    {
                        throw new NSGetterRuntimeError($"Missing target row '{writableRowId}'.");
                    }
                    ApplyField(row, value);
                    row.updatedAt = NeoTimestamp.Now();
                    StoreWritableRow(plan, ownership, row, ctx);
                });
            }

            // A field write replaces its one stored row at the same id, the
            // way a scalar assignment's leaf write does. A first write over
            // a virtual row, and a row a placement could read, prepare the
            // plan below instead.
            private bool TryWriteLeaf(NeoClient client, object? value, NSGetterEvaluator.Context ctx)
            {
                var node = resolvedNode;
                var current = resolved;
                if (current == null)
                {
                    EnsureWritableRow(client, rowId, ownership, node);
                    current = client.ReadValue(ownership, rowId, ref node);
                    if (current == null || !IsStructuredLeafRow(current))
                        return false;
                }
                // Only an explicit stored component can be unchanged. The first
                // assignment over an inherited default must still pin the row.
                if (current is Vector2MemberValue or Vector3MemberValue
                    && ReferenceEquals(current, NeoClient.StoredRow(node, ownership))
                    && ReadField(current) is double previous
                    && BitConverter.DoubleToInt64Bits(previous) == BitConverter.DoubleToInt64Bits(RequireComponent(value))
                    && client.CanWriteStructuredLeaf(ownership, current, ref node, unchanged: true))
                    return true;
                // ApplyField composes a fresh payload, leaving all prior views intact.
                MemberValue next = current.CopySharingPayload();
                if (!client.CanWriteStructuredLeaf(ownership, next, ref node))
                    return false;
                ApplyField(next, value);
                next.updatedAt = NeoTimestamp.Now();
                client.WriteStructuredLeaf(ownership, next, node!);
                NSGetterEvaluator.RefreshCachedRowAfterWrite(next, ctx, ownership);
                return true;
            }

            private object? ReadField(MemberValue row)
            {
                switch (row)
                {
                    case SpriteMemberValue sprite:
                        {
                            SpriteValue? current = sprite.value;
                            if (current is null)
                                return null;
                            RequireLegalKey(NeoAnimationLeafKind.Sprite);
                            return field == NeoAnimationLeafFields.FileIdKey
                                ? current.fileId
                                : (object)current.sliceIndex;
                        }
                    case Vector3MemberValue vector3:
                        {
                            NeoVector3Value? current = vector3.value;
                            if (current is null)
                                return null;
                            RequireLegalKey(NeoAnimationLeafKind.Vector3);
                            return field switch
                            {
                                "x" => current.x,
                                "y" => current.y,
                                _ => current.z,
                            };
                        }
                    case Vector2MemberValue vector2:
                        {
                            NeoVector2Value? current = vector2.value;
                            if (current is null)
                                return null;
                            RequireLegalKey(NeoAnimationLeafKind.Vector2);
                            return field == "x" ? current.x : current.y;
                        }
                    case ColorMemberValue color:
                        {
                            NeoColorValue? current = color.value;
                            if (current is null)
                                return null;
                            RequireLegalKey(NeoAnimationLeafKind.Color);
                            return field switch
                            {
                                "r" => current.r,
                                "g" => current.g,
                                "b" => current.b,
                                _ => current.a,
                            };
                        }
                    default:
                        return null;
                }
            }

            /// <summary>
            /// Read-modify-write. A fresh payload object is composed from the
            /// row's current value and then installed, rather than mutating the
            /// existing payload in place, so nothing that still aliases the
            /// pre-write instance observes a torn value.
            /// </summary>
            private void ApplyField(MemberValue row, object? value)
            {
                switch (row)
                {
                    case SpriteMemberValue sprite:
                        sprite.value = (SpriteValue)ComposeField(
                            RequireLeafValue(sprite.value, NeoAnimationLeafKind.Sprite),
                            value);
                        return;
                    case Vector3MemberValue vector3:
                        vector3.value = (NeoVector3Value)ComposeField(
                            RequireLeafValue(vector3.value, NeoAnimationLeafKind.Vector3),
                            value);
                        return;
                    case Vector2MemberValue vector2:
                        vector2.value = (NeoVector2Value)ComposeField(
                            RequireLeafValue(vector2.value, NeoAnimationLeafKind.Vector2),
                            value);
                        return;
                    case ColorMemberValue color:
                        color.value = (NeoColorValue)ComposeField(
                            RequireLeafValue(color.value, NeoAnimationLeafKind.Color),
                            value);
                        return;
                    default:
                        throw new NSGetterRuntimeError(
                            "Assignment receiver must be a list, dictionary, or class object.");
                }
            }

            /// <summary>
            /// Whether <paramref name="value"/> is a structured leaf payload a
            /// field write can compose over.
            /// </summary>
            internal static bool IsStructuredLeafValue(object? value)
            {
                return value is SpriteValue
                    || value is NeoVector2Value
                    || value is NeoColorValue;
            }

            /// <summary>
            /// A field write on a NeoScript local that holds a structured leaf.
            /// The leaf is a value type, so the write composes a fresh payload
            /// for the local to rebind rather than mutating one that another
            /// local or a memoized getter result may share.
            /// </summary>
            internal static object ComposeLocalField(
                object current,
                string field,
                TypeInfo fieldType,
                object? value)
            {
                var target = Create("local", field, fieldType, NeoValueOwnership.Session, rent: true);
                try
                {
                    return target.ComposeField(current, value);
                }
                finally
                {
                    target.Release();
                }
            }

            /// <summary>
            /// Returns a new payload equal to <paramref name="current"/> with
            /// this target's field replaced by <paramref name="value"/>.
            /// </summary>
            private object ComposeField(object current, object? value)
            {
                switch (current)
                {
                    case SpriteValue sprite:
                        {
                            RequireLegalKey(NeoAnimationLeafKind.Sprite);
                            var composed = sprite.Copy();
                            if (field == NeoAnimationLeafFields.FileIdKey)
                            {
                                // §2.2: the right-hand side is a registry symbol,
                                // which lowers to the project file record id — a
                                // bare string on the wire.
                                if (value is null)
                                {
                                    composed.fileId = null!;
                                }
                                else if (value is string fileId)
                                {
                                    composed.fileId = fileId;
                                }
                                else
                                {
                                    throw new NSGetterRuntimeError(
                                        "Sprite field 'fileId' must be a project image reference or null.");
                                }
                            }
                            else
                            {
                                int sliceIndex = RequireInteger(value);
                                if (sliceIndex < 0)
                                {
                                    throw new NSGetterRuntimeError(
                                        "Sprite field 'sliceIndex' must be 0 or greater.");
                                }
                                composed.sliceIndex = sliceIndex;
                            }
                            return composed;
                        }
                    case NeoVector3Value vector3:
                        {
                            RequireLegalKey(NeoAnimationLeafKind.Vector3);
                            double component = RequireComponent(value);
                            return new NeoVector3Value
                            {
                                x = field == "x" ? component : vector3.x,
                                y = field == "y" ? component : vector3.y,
                                z = field == "z" ? component : vector3.z,
                            };
                        }
                    case NeoVector2Value vector2:
                        {
                            RequireLegalKey(NeoAnimationLeafKind.Vector2);
                            double component = RequireComponent(value);
                            return new NeoVector2Value
                            {
                                x = field == "x" ? component : vector2.x,
                                y = field == "y" ? component : vector2.y,
                            };
                        }
                    case NeoColorValue color:
                        {
                            RequireLegalKey(NeoAnimationLeafKind.Color);
                            float channel = RequireColorChannel(value);
                            return new NeoColorValue
                            {
                                r = field == "r" ? channel : color.r,
                                g = field == "g" ? channel : color.g,
                                b = field == "b" ? channel : color.b,
                                a = field == "a" ? channel : color.a,
                            };
                        }
                    default:
                        throw new NSGetterRuntimeError(
                            "Assignment receiver must be a list, dictionary, or class object.");
                }
            }

            /// <summary>
            /// A stored vector row cannot tell Vector2 from Vector2Int — the
            /// member declaration can, and so can the resolver, which types an
            /// integer vector's components as Int. That is the only signal
            /// available on this path, and it is the authoritative one.
            /// </summary>
            private NeoAnimationLeafKind NarrowKind(NeoAnimationLeafKind kind)
            {
                if (fieldType.type != MemberKind.Int)
                    return kind;
                return kind switch
                {
                    NeoAnimationLeafKind.Vector2 => NeoAnimationLeafKind.Vector2Int,
                    NeoAnimationLeafKind.Vector3 => NeoAnimationLeafKind.Vector3Int,
                    _ => kind,
                };
            }

            private void RequireLegalKey(NeoAnimationLeafKind kind)
            {
                if (NeoAnimationLeafFields.IsLegalKey(kind, field))
                    return;
                NeoAnimationLeafKind narrowed = NarrowKind(kind);
                throw new NSGetterRuntimeError(
                    $"'{field}' is not a field of a {NeoAnimationLeafFields.Describe(narrowed)} value. Legal fields: {string.Join(", ", NeoAnimationLeafFields.LegalKeys(narrowed))}.");
            }

            /// <summary>
            /// P42 §1.3: there is no record to merge a field into when the leaf
            /// is null, so the write is rejected rather than inventing siblings.
            /// </summary>
            private T RequireLeafValue<T>(T? current, NeoAnimationLeafKind kind)
                where T : class
            {
                if (current is not null)
                    return current;
                throw new NSGetterRuntimeError(
                    $"Cannot assign field '{field}' because the {NeoAnimationLeafFields.Describe(NarrowKind(kind))} value at '{rowId}' is null.");
            }

            /// <summary>
            /// A vector component. Integral only when the resolver typed the
            /// field as Int, which it does for exactly Vector2Int and
            /// Vector3Int — P42 §1.4's "no runtime coercion" rule.
            /// </summary>
            private double RequireComponent(object? value)
            {
                double numeric = value is double d ? d : ToDouble(value, $"Vector field '{field}'");
                if (double.IsNaN(numeric) || double.IsInfinity(numeric))
                {
                    throw new NSGetterRuntimeError(
                        $"Vector field '{field}' must be a finite number.");
                }
                if (fieldType.type == MemberKind.Int
                    && !NeoNumbers.IsWhole(numeric))
                {
                    throw new NSGetterRuntimeError($"Vector field '{field}' must be an integer on an integer vector; found {numeric}.", NeoErrorContract.NeoArgumentError);
                }
                return fieldType.type == MemberKind.Int ? numeric : (float)numeric;
            }

            /// <summary>
            /// P42 decision D2: a colour channel outside <c>[0, 1]</c> is
            /// <b>rejected</b>, never clamped — matching
            /// <c>NeoColorValueConverter</c>, which already refuses one on
            /// deserialize.
            /// </summary>
            private float RequireColorChannel(object? value)
            {
                return NSGetterEvaluator.ColorChannel(ToDouble(value, $"Colour channel '{field}'"), field);
            }

            private int RequireInteger(object? value)
            {
                double numeric = ToDouble(value, $"Sprite field '{field}'");
                if (!NeoNumbers.IsWhole(numeric)
                    || double.IsNaN(numeric)
                    || double.IsInfinity(numeric))
                {
                    throw new NSGetterRuntimeError(
                        $"Sprite field '{field}' must be a whole number.");
                }
                return (int)numeric;
            }
        }

        private static MemberValue ReplacementLeaf(JsonMember member, object? value, string id, MemberValue existing)
        {
            MemberValue next = MemberValueFactory.Create(member, value, id, existing.createdAt, NeoTimestamp.Now());
            next.classId = next.valueType is null ? existing.classId : null;
            next.sourceValueId = existing.sourceValueId;
            next.mapKey = existing.mapKey;
            return next;
        }

        // Non-null scalar entries only use the conversion rule. Build each
        // declaration once through the same factory as the general writer.
        private static readonly JsonMember IntegerEntry = MemberFromTypeInfo(new PrimitiveTypeInfo { type = MemberKind.Int, required = true });
        private static readonly JsonMember FloatEntry = MemberFromTypeInfo(new PrimitiveTypeInfo { type = MemberKind.Float, required = true });
        private static readonly JsonMember BooleanEntry = MemberFromTypeInfo(new PrimitiveTypeInfo { type = MemberKind.Bool, required = true });

        private static JsonMember? ScalarEntry(TypeInfo type, object? value) => type.type switch
        {
            MemberKind.Int when value is int or double => IntegerEntry,
            MemberKind.Float when value is double or float or int => FloatEntry,
            MemberKind.Bool when value is bool => BooleanEntry,
            _ => null,
        };

        // A release or structural edit can change the parent or which entry
        // a slot names. Resolve those against the pending collection instead.
        private static NeoValueNode? StableParent(NeoClient client, string id)
        {
            if (client.HoldsScriptAliases || !client.CanHoldWrite(id))
                return null;
            var parent = client.ValueNode(id);
            return client.PendingScriptWrites?.Touches(id, parent) == true ? null : parent;
        }

        private static bool TryWriteEntryLeaf(NeoClient client, NeoValueNode parent, NeoValueOwnership ownership,
            string id, JsonMember member, object value)
        {
            if (client.IsSharedValue(id))
                return false;
            var node = client.ValueNode(id);
            var current = client.PendingScriptWrites is { } batch && batch.Touches(id, node)
                ? batch.Leaf(ownership, id) : NeoClient.StoredRow(node, ownership);
            if (current is not (NumberMemberValue or BoolMemberValue) || current.IsRemoved
                || current.genericBindings != null || current.typeSource != null)
                return false;
            EnsureWritableRow(client, parent.id, ownership, parent);
            // Entry assignments still write when equal, as StageInPlaceReplacement does.
            var next = ReplacementLeaf(member, value, id, current);
            return client.TryWriteLeaf(ownership, next, member, null, node);
        }

        private sealed class NeoDictionaryEntryWriteTarget : NeoResolvedWriteTarget
        {
            private readonly string parentRowId;
            private readonly object? key;
            private readonly TypeInfo typeInfo;
            private readonly JsonMember? entryMember;
            private readonly DictionaryMember? declaration;
            private readonly NeoValueOwnership ownership;

            public NeoDictionaryEntryWriteTarget(
                string parentRowId,
                object? key,
                TypeInfo typeInfo,
                JsonMember? entryMember,
                NeoValueOwnership ownership, DictionaryMember? declaration = null)
            {
                this.declaration = declaration;
                this.parentRowId = parentRowId;
                this.key = key;
                this.typeInfo = typeInfo;
                this.entryMember = entryMember;
                this.ownership = ownership;
            }

            public override object? ReadCurrentValue(
                NeoClient client,
                NSGetterEvaluator.Context ctx)
            {
                if (!client.TryGetValue(ownership, parentRowId, out ObjectMemberValue? parent)
                    || parent.value == null
                    || NSGetterEvaluator.StoredDictionaryKey(parent, ownership, key, ctx, out _, declaration) is not { } canonicalKey
                    || !parent.value.TryGetValue(canonicalKey, out var childId)
                    || !client.TryGetValue(ownership, childId, out MemberValue? child))
                {
                    return null;
                }
                return ReadRowValue(child);
            }

            private string? StoredSlot(NeoClient client, DictionaryMember dictionary)
            {
                if (dictionary.keyMemberId == null)
                    return key as string;
                // The first write builds the value-key index in the normal writer.
                return NSGetterEvaluator.CachedStoredEquality(client, ownership, parentRowId) is { UsesPrimitiveEquality: true } keys
                    ? keys.Find(key) : null;
            }

            public override void Write(
                NeoClient client,
                object? value,
                NSGetterEvaluator.Context ctx)
            {
                // The slot still names the same id, so active cursors need no
                // dictionary refresh. They read the pending value at that id.
                if (declaration != null && ScalarEntry(typeInfo, value) is { } scalar
                    && (entryMember == null || entryMember.kind == scalar.kind)
                    && StableParent(client, parentRowId) is { } parent
                    && NeoClient.StoredRow(parent, ownership) is ObjectMemberValue { comparer: null, value: { } entries }
                    && StoredSlot(client, declaration) is string slot && entries.TryGetValue(slot, out var entryId)
                    && TryWriteEntryLeaf(client, parent, ownership, entryId, entryMember ?? scalar, value!))
                    return;
                var target = new NeoDictionaryWriteTarget(parentRowId, typeInfo, entryMember, ownership) { Declaration = declaration };
                target.Set(client, key, value, ctx);
            }
        }

        private static bool IsCollectionWrite(TypeInfo type, NSGetterEvaluator.Context ctx)
        {
            if (type.type == MemberKind.Generic)
                type = NSGetterEvaluator.CloseContextType(type, ctx);
            return type.type is MemberKind.List or MemberKind.Set or MemberKind.Dictionary;
        }

        private sealed class NeoListIndexWriteTarget : NeoResolvedWriteTarget
        {
            private readonly string parentRowId;
            private readonly int index;
            private readonly TypeInfo typeInfo;
            private readonly NeoValueOwnership ownership;

            public NeoListIndexWriteTarget(
                string parentRowId,
                int index,
                TypeInfo typeInfo,
                NeoValueOwnership ownership)
            {
                this.parentRowId = parentRowId;
                this.index = index;
                this.typeInfo = typeInfo;
                this.ownership = ownership;
            }

            public override object? ReadCurrentValue(
                NeoClient client,
                NSGetterEvaluator.Context ctx)
            {
                if (!client.TryGetValue(parentRowId, out ArrayMemberValue? parent)
                    || parent.value == null
                    || index < 0
                    || index >= parent.value.Length
                    || !client.TryGetValue(parent.value[index], out MemberValue? child))
                {
                    throw NeoCollectionErrors.ListIndexRange();
                }
                return ReadRowValue(child);
            }

            public override void Write(
                NeoClient client,
                object? value,
                NSGetterEvaluator.Context ctx)
            {
                if (ScalarEntry(typeInfo, value) is { } scalar
                    && StableParent(client, parentRowId) is { } listNode
                    && NeoClient.StoredRow(listNode, ownership) is ArrayMemberValue { value: { } entryIds }
                    && (uint)index < (uint)entryIds.Length
                    && TryWriteEntryLeaf(client, listNode, ownership, entryIds[index], scalar, value!))
                {
                    NSGetterEvaluator.InvalidateEnumeration(listNode);
                    return;
                }
                string? referenceId = TryGetClassValueReferenceId(value, typeInfo, ctx, out string? id) ? id : null;
                if (referenceId is not null)
                    RequireInterfaceSlotAdmits(client, typeInfo, referenceId, parentRowId, null);
                if (value is RuntimeTuple tuple)
                {
                    // P223. The entry's own tuple keeps its lists (neo-compose#3257).
                    string? existingId = client.TryGetValue(parentRowId, out ArrayMemberValue? parent)
                        && parent.value is { } ids && index >= 0 && index < ids.Length ? ids[index] : null;
                    NeoGeneratedTypesSupport.RefuseOwnedTupleCollections(client, tuple, ctx, ownership, existingId, parentRowId);
                    value = NSGetterEvaluator.ResolveStoredCollection(value, ctx);
                }
                // A detached slot's list attaches before staging, so the entry can share its row.
                else if (referenceId is null && IsCollectionWrite(typeInfo, ctx))
                    value = NSGetterEvaluator.AttachDetachedCollection(value, ctx);
                client.CommitLetGoCollections(value, ctx);
                // Publish the previous binding before retaining its outgoing alias.
                if (client.HasPendingScriptWrites && IsCollectionWrite(typeInfo, ctx))
                    ReadCurrentValue(client, ctx);
                WriteCollection(client, parentRowId, null, batch =>
                {
                    EnsureWritableRow(client, parentRowId, ownership);
                    NeoWritePlan plan = batch.Plan;
                    // A value replaces the entry's row in place, which leaves
                    // the list as it is; only a new entry changes it.
                    var pending = batch.Collection(ownership, parentRowId) as NeoWriteBatch.PendingList;
                    ArrayMemberValue? committed = null;
                    if (pending is null && !plan.TryGet(ownership, parentRowId, out committed))
                        throw new NSGetterRuntimeError($"Missing list row '{parentRowId}'.");
                    int count = pending?.Count ?? committed!.value?.Length ?? 0;
                    if (index < 0 || index >= count)
                        throw NeoCollectionErrors.ListIndexRange();
                    MemberValue listRow = pending?.Row ?? committed!;
                    string childId = pending is not null ? pending[index] : committed!.value![index];
                    JsonMember entryMember = pending?.EntryMember
                        ?? (pending is not null
                            ? EntryMember(batch, pending, typeInfo)
                            : EntryMember(client, listRow, typeInfo));
                    // P127 §8.1. An entry takes an unplaced graph's collection, or lets
                    // go of a row another slot holds, as a field does.
                    string? entryReferenceId = referenceId;
                    if (referenceId is null && entryMember is not LookupMember)
                        switch (ResolveSlotWrite(client, entryMember, value, ownership, listRow.id, childId, ctx, out string? sharedId))
                        {
                            case SlotWrite.Share:
                                entryReferenceId = sharedId;
                                break;
                            case SlotWrite.Release:
                                entryReferenceId = CreateReleasedEntryRow(plan, client, ownership, entryMember, value,
                                    CollectionRowEnv(client, listRow), $"[{index}]", parentRowId, ctx);
                                break;
                        }
                    // A reference entry selects its target; only an owned one adopts it.
                    if (entryReferenceId is null || entryMember is LookupMember)
                    {
                        if (!client.TryGetValue(childId, out MemberValue? existing))
                            throw new NSGetterRuntimeError($"Missing list child row '{childId}'.");
                        string? sourceId = null;
                        if (entryMember is ListMember or DictionaryMember
                            && TryGetValueReferenceId(value, ctx, out sourceId) && sourceId == childId)
                            return;
                        var targetEnv = CollectionRowEnv(client, listRow);
                        var assignedCollection = value;
                        if (sourceId is not null)
                            value = NSGetterEvaluator.CopiedCollectionContents(value!, ctx);
                        Action? releasedBox = NSGetterEvaluator.PrepareReplacedBox(existing, value, ctx, ownership, plan.HeldBy);
                        var next = CreateValueRow(
                            plan, client,
                            ownership,
                            entryMember,
                            value,
                            childId,
                            existing.createdAt,
                            NeoTimestamp.Now(),
                            ctx,
                            targetEnv,
                            NeoGeneratedTypesSupport.CollectionInsertion.Assignment(entryMember, plan, ctx, ownership, childId),
                            $"[{index}]", parentRowId);
                        // Retention can retarget aliases immediately in a held batch. Validate the incoming row first.
                        NSGetterEvaluator.PrepareAssignedCollectionAlias(plan, ctx, ownership, childId, entryMember, assignedCollection, targetEnv, entryReplacement: next);
                        next.classId = next.valueType is null ? existing.classId : null;
                        ShadowAuthoredRow(plan, client, ownership, parentRowId);
                        StoreReplacedRow(plan, client, ownership, next, entryMember, ctx, releasedBox, pending);
                        return;
                    }
                    string importedId = ImportClassValueReference(
                        plan, client,
                        ownership,
                        entryReferenceId,
                        ctx,
                        childId,
                        listRow.id);
                    if (importedId == childId)
                        return;
                    client.RestampAdoptedValue(plan, ownership, importedId, entryMember, listRow, allocations: ctx.allocationTracker);
                    // The list changes last: one that throws leaves it as it was.
                    NeoWriteBatch.PendingList list = batch.List(ownership, parentRowId, ctx, null);
                    PlaceEntry(batch, list, importedId);
                    batch.Gain(ownership, importedId, parentRowId);
                    batch.AfterCommit(() => ctx.allocationTracker.RegisterConstructedParent(
                        importedId,
                        parentRowId));
                    batch.Release(ownership, list.Set(index, importedId, NeoTimestamp.Now()), entryMember, parentRowId);
                });
                NSGetterEvaluator.InvalidateStoredEnumeration(parentRowId, ctx);
            }
        }

        private abstract class NeoResolvedCollectionTarget
        {
            internal readonly string rowId;
            internal readonly NeoValueOwnership ownership;
            internal JsonMember? Declaration;

            protected NeoResolvedCollectionTarget(string rowId, NeoValueOwnership ownership)
            {
                this.rowId = rowId;
                this.ownership = ownership;
            }

            /// <param name="reference">Entries compare by identity (Class and collection values).</param>
            public abstract void Mutate(
                NeoClient client,
                string mutation,
                object?[] args,
                bool reference,
                NSGetterEvaluator.Context ctx);
        }

        private sealed class NeoUnorderedListWriteTarget : NeoResolvedCollectionTarget
        {
            private readonly NeoWritePlan? preparedPlan;
            private readonly ListMember member;

            public NeoUnorderedListWriteTarget(string rowId, ListMember member, NeoValueOwnership ownership, NeoWritePlan? preparedPlan = null)
                : base(rowId, ownership)
            {
                this.preparedPlan = preparedPlan;
                this.member = member;
            }

            public override void Mutate(NeoClient client, string mutation, object?[] args,
                bool reference, NSGetterEvaluator.Context ctx)
            {
                NeoMemberListWritable list = (NeoMemberListWritable)NeoMember.CreateWritable(client, member, rowId, ownership);
                TypeInfo entryType = MemberKindInfo(list.EntryMember);
                switch (mutation)
                {
                    case CollectionMutationKind.Add:
                        PrepareWrite(client, plan =>
                        {
                            NeoValueWritePayload payload;
                            object? local = null;
                            NeoGeneratedTypesSupport.CollectionInsertion? insertion = null;
                            if (TryGetClassValueReferenceId(args[0], entryType, ctx, out string? referenceId))
                            {
                                RequireInterfaceSlotAdmits(client, entryType, referenceId!, rowId, null);
                                string importedId = ImportClassValueReference(plan, client, ownership, referenceId!, ctx,
                                    destinationParentId: rowId);
                                payload = NeoValueWritePayload.FromValueReference(importedId, null);
                            }
                            // A collection a Clear or Remove let go joins as itself (dn#677).
                            else if (list.EntryMember is ListMember or DictionaryMember
                                && NSGetterEvaluator.FindRowReference(args[0], ctx, observe: false) is { ownership: NeoValueOwnership.Session } released
                                && !client.TryFindOwnedParent(NeoValueOwnership.Session, released.valueId, out _, out _))
                            {
                                string importedId = ImportClassValueReference(plan, client, ownership, released.valueId, ctx,
                                    destinationParentId: rowId);
                                payload = NeoValueWritePayload.FromValueReference(importedId, null);
                            }
                            else
                            {
                                // P112 §1.3. A reference entry's row stores its Lookup selection.
                                object? value = args[0] switch
                                {
                                    NSSlotReference slot => new[] { slot.TargetId },
                                    INeoValuePayloadProvider provider => provider.ToNeoValuePayload(),
                                    _ => args[0],
                                };
                                // An unordered entry has one List, so another entry an
                                // unplaced graph holds is copied.
                                if (list.EntryMember is ListMember or DictionaryMember
                                    && NSGetterEvaluator.FindRowReference(value, ctx, observe: false) is { ownership: NeoValueOwnership.Session } held
                                    && client.TryFindOwnedParent(NeoValueOwnership.Session, held.valueId, out string? holder, out NeoValueOwnership holderOwnership))
                                {
                                    if (client.IsPlacedValue(holderOwnership, holder))
                                        throw new NSGetterRuntimeError(client.OwnershipError(held.valueId, holder, client.DeclaredSlotName(member.id)));
                                    value = NSGetterEvaluator.CopiedCollectionContents(value!, ctx);
                                }
                                // A literal's local collections become the entry's rows, and
                                // a stored one inside it shares or refuses by ownership. A
                                // stored collection added directly keeps its untracked path.
                                bool literal = list.EntryMember is ListMember or DictionaryMember
                                    && !TryGetValueReferenceId(value, ctx, out _);
                                insertion = literal ? new NeoGeneratedTypesSupport.CollectionInsertion(plan, ctx, ownership) : null;
                                if (insertion?.Reserve(list.EntryMember, value) == true)
                                    local = value;
                                value = NeoGeneratedTypesSupport.MaterializeCollectionAssignment(
                                    client, list.EntryMember, value, ownership, ctx, plan,
                                    NeoGenericResolution.RowEnv(client, list.value, list.member), insertion, holderId: rowId);
                                payload = NeoValueWritePayload.FromValue(value);
                            }
                            string addedId = list.PrepareAddSerialized(plan, payload);
                            // The local follows its entry, as an ordered List's added local does (neo-compose#3244).
                            if (local is not null && plan.TryGet(ownership, addedId, out MemberValue? added))
                                insertion!.Publish(list.EntryMember, local, added);
                            plan.AfterCommit(() => ctx.allocationTracker.RegisterConstructedParent(addedId, rowId));
                        }, preparedPlan);
                        break;
                    case CollectionMutationKind.Remove:
                        string? removeId = null;
                        if (reference)
                            removeId = ReferenceIdOf(args[0], ctx);
                        else if (TryGetClassValueReferenceId(args[0], entryType, ctx, out string? id))
                            removeId = id;
                        string? slotTarget = SlotTargetOf(args[0], list.EntryMember, ctx);
                        foreach (string entryId in list.ResolveEntryValueIds())
                        {
                            if (slotTarget is not null
                                ? StoresTarget(client, entryId, slotTarget)
                                : entryId == removeId || (removeId is null && (!reference || args[0] is null)
                                    && client.TryGetValue(ownership, entryId, out MemberValue? entry)
                                    && NSGetterEvaluator.CollectionValueEqual(ReadEntryValue(entry, list.EntryMember, ctx, ownership), args[0], list.EntryMember is DecimalMember, ctx)))
                            {
                                WriteCollection(client, rowId, preparedPlan, batch => list.PrepareRemoveUnorderedEntry(batch.Plan, entryId));
                                NSGetterEvaluator.InvalidateStoredEnumeration(rowId, ctx);
                                break;
                            }
                        }
                        break;
                    case CollectionMutationKind.RemoveAt:
                        int index = ToInt(args[0], "RemoveAt index");
                        var ids = list.ResolveEntryValueIds();
                        if (index < 0 || index >= ids.Count)
                            throw NeoCollectionErrors.ListIndexRange();
                        WriteCollection(client, rowId, preparedPlan, batch => list.PrepareRemoveUnorderedEntry(batch.Plan, ids[index]));
                        break;
                    case CollectionMutationKind.Clear:
                        var removedIds = list.ResolveEntryValueIds();
                        WriteCollection(client, rowId, preparedPlan, batch =>
                        {
                            foreach (string removedId in removedIds)
                                list.PrepareRemoveUnorderedEntry(batch.Plan, removedId);
                        });
                        break;
                    default:
                        throw new NSGetterRuntimeError($"Unsupported unordered list mutation '{mutation}'.");
                }
                if (mutation != CollectionMutationKind.Remove)
                    NSGetterEvaluator.InvalidateStoredEnumeration(rowId, ctx);
                if (preparedPlan is null)
                    NSGetterEvaluator.InvalidateCachedCollection(rowId, ownership, ctx);
                else
                    preparedPlan.AfterCommit(() => NSGetterEvaluator.InvalidateCachedCollection(rowId, ownership, ctx));
            }
        }

        private sealed class NeoListWriteTarget : NeoResolvedCollectionTarget
        {
            private readonly NeoWritePlan? preparedPlan;
            private readonly TypeInfo entryTypeInfo;
            private readonly JsonMember? entryMember;
            // A Set skips an Add whose key it holds and removes by key.
            private readonly bool isSet;

            public NeoListWriteTarget(
                string rowId,
                TypeInfo entryTypeInfo,
                JsonMember? entryMember,
                NeoValueOwnership ownership,
                NeoWritePlan? preparedPlan = null,
                bool isSet = false)
                : base(rowId, ownership)
            {
                this.preparedPlan = preparedPlan;
                this.entryTypeInfo = entryTypeInfo;
                this.entryMember = entryMember;
                this.isSet = isSet;
            }

            internal bool TrySkipDuplicateAdd(NeoClient client, object? value)
            {
                if (!isSet || preparedPlan != null || !client.CanHoldWrite(rowId)
                    || client.PendingScriptWrites?.Touches(rowId) == true
                    || NSGetterEvaluator.CachedStoredEquality(client, ownership, rowId) is not { UsesPrimitiveEquality: true } keys
                    || keys.Find(value) == null)
                    return false;
                EnsureWritableRow(client, rowId, ownership);
                return true;
            }

            public override void Mutate(
                NeoClient client,
                string mutation,
                object?[] args,
                bool reference,
                NSGetterEvaluator.Context ctx)
            {
                bool inserts = mutation is CollectionMutationKind.Add or CollectionMutationKind.Insert;
                int valueIndex = mutation == CollectionMutationKind.Insert ? 1 : 0;
                if (inserts)
                    RequireStoredInterfaceValue(entryTypeInfo,
                        args[valueIndex], ctx, entryMember?.name ?? rowId);
                string? referenceId = null;
                if (reference && mutation == CollectionMutationKind.Remove)
                {
                    referenceId = ReferenceIdOf(args[0], ctx);
                }
                else if ((inserts || mutation == CollectionMutationKind.Remove)
                    && entryMember is not LookupMember
                    && (entryTypeInfo.type == MemberKind.Class || entryMember is ClassMember or ListMember or DictionaryMember
                        || entryMember is ObjectMember && TakesObjectByReference(args[valueIndex], ctx))
                    && TryGetInsertionReferenceId(entryMember,
                        args[valueIndex],
                        ctx,
                        out string? id))
                {
                    // The closed entry member decides: a generic bound to a
                    // Class imports the referenced value like a Class entry.
                    referenceId = id;
                    if (inserts && entryMember is not null)
                        RequireInterfaceSlotAdmits(client, entryMember, id!, rowId, null);
                }
                // Resolve the copied payload before staging, while source writes can commit.
                // Set membership still probes the original tuple's handle identities.
                object? insertedValue = inserts ? args[valueIndex] : null;
                if (insertedValue is RuntimeTuple)
                    insertedValue = NSGetterEvaluator.ResolveStoredCollection(insertedValue, ctx);
                client.CommitLetGoCollections(insertedValue, ctx);
                NeoGeneratedTypesSupport.CollectionInsertion? insertion = null;
                WriteCollection(client, rowId, preparedPlan, batch =>
                {
                    EnsureWritableRow(client, rowId, ownership);
                    if (mutation == CollectionMutationKind.Clear)
                    {
                        if (!batch.CanSkipClear<ArrayMemberValue>(ownership, rowId))
                        {
                            var pending = batch.List(ownership, rowId, ctx, this);
                            JsonMember releaseMember = entryMember ?? EntryMember(batch, pending, entryTypeInfo);
                            foreach (string clearedId in pending.Clear(NeoTimestamp.Now(), isSet ? batch.Plan : null))
                                batch.Release(ownership, clearedId, releaseMember, rowId);
                        }
                        if (isSet)
                            NSGetterEvaluator.StoredSetRemoval(rowId, ctx, null);
                        else
                            NSGetterEvaluator.InvalidateStoredEnumeration(rowId, ctx);
                        return;
                    }
                    NeoWriteBatch.PendingList list = batch.List(ownership, rowId, ctx, this);
                    NeoTimestamp now = NeoTimestamp.Now();
                    switch (mutation)
                    {
                        case CollectionMutationKind.Sort:
                        case CollectionMutationKind.Reverse:
                            var order = new string[args.Length];
                            for (int index = 0; index < order.Length; index++)
                                order[index] = args[index] as string ?? throw new NSGetterRuntimeError($"{mutation} stored entry must retain its value id.");
                            list.Reorder(order, now);
                            NSGetterEvaluator.InvalidateStoredEnumeration(rowId, ctx);
                            return;
                        case CollectionMutationKind.Insert:
                        case CollectionMutationKind.Add:
                            {
                                int insertionIndex = mutation == CollectionMutationKind.Insert
                                    ? ToInt(args[0], "Insert index")
                                    : list.Count;
                                if (insertionIndex < 0 || insertionIndex > list.Count)
                                    throw NeoCollectionErrors.ListInsertRange();
                                if (isSet && FindSetEntry(batch, list, args[0], referenceId, ctx) is not null)
                                    return;
                                if (args[valueIndex] is RuntimeTuple tuple)
                                    NeoGeneratedTypesSupport.RefuseOwnedTupleCollections(client, tuple, ctx, ownership, null, list.Row.id);
                                string childId;
                                if (referenceId is not null)
                                {
                                    childId = ImportClassValueReference(
                                        batch.Plan, client,
                                        ownership,
                                        referenceId,
                                        ctx,
                                        ReplayedDestination(batch.Plan, client, referenceId),

                                        destinationParentId: list.Row.id);
                                    client.RestampAdoptedValue(batch.Plan, ownership, childId,
                                        entryMember ?? EntryMember(client, list.Row, entryTypeInfo), list.Row, allocations: ctx.allocationTracker);
                                    string importedId = childId;
                                    batch.AfterCommit(() => ctx.allocationTracker.RegisterConstructedParent(
                                        importedId,
                                        rowId));
                                }
                                else
                                {
                                    childId = NeoGeneratedTypesSupport.NewRowId();
                                    batch.Plan.Set(ownership, CreateValueRow(
                                        batch.Plan, client,
                                        ownership,
                                        NullableEntry(entryMember ?? EntryMember(batch, list, entryTypeInfo), insertedValue, entryTypeInfo),
                                        insertedValue,
                                        childId,
                                        now,
                                        now,
                                        ctx,
                                        CollectionRowEnv(client, list.Row, list.CollectionMember ?? Declaration),
                                        insertion ??= new NeoGeneratedTypesSupport.CollectionInsertion(batch.Plan, ctx, ownership),
                                        path: $"[{insertionIndex}]", pathContainerId: rowId));
                                }
                                PlaceEntry(batch, list, childId);
                                if (isSet)
                                    list.AddSetEntry(childId, now);
                                else
                                    list.Insert(insertionIndex, childId, now);
                                batch.Gain(ownership, childId, rowId);
                                NSGetterEvaluator.InvalidateStoredEnumeration(rowId, ctx);
                                return;
                            }
                        case CollectionMutationKind.RemoveAt:
                            {
                                int index = ToInt(args[0], "RemoveAt index");
                                if (index < 0 || index >= list.Count)
                                    throw NeoCollectionErrors.ListIndexRange();
                                batch.Release(ownership, list.RemoveAt(index, now), entryMember ?? EntryMember(batch, list, entryTypeInfo), rowId);
                                NSGetterEvaluator.InvalidateStoredEnumeration(rowId, ctx);
                                return;
                            }
                        case CollectionMutationKind.Remove:
                            if (isSet)
                            {
                                if (FindSetEntry(batch, list, args[0], referenceId, ctx) is { } match && list.RemoveSetEntry(match, now))
                                {
                                    batch.Release(ownership, match, entryMember ?? EntryMember(batch, list, entryTypeInfo), rowId);
                                    NSGetterEvaluator.StoredSetRemoval(rowId, ctx, match);
                                }
                                return;
                            }
                            JsonMember removeMember = entryMember ?? EntryMember(batch, list, entryTypeInfo);
                            string? slotTarget = removeMember is LookupMember { Selection: NeoMemberSelectionKind.Single }
                                ? ReferenceIdOf(args[0], ctx) : SlotTargetOf(args[0], removeMember, ctx);
                            for (int i = 0; i < list.Count; i++)
                            {
                                bool match = removeMember is LookupMember { Selection: NeoMemberSelectionKind.Single }
                                    && ctx.allocationTracker.LocalSelections?.Matches(ownership, list[i], args[0], batch.Plan) == true
                                    || (slotTarget is not null
                                    ? StoresTarget(client, list[i], slotTarget)
                                    : list[i] == referenceId
                                        || (!reference || args[0] is null)
                                            && client.TryGetValue(list[i], out MemberValue? child)
                                            && NSGetterEvaluator.CollectionValueEqual(ReadEntryValue(child, removeMember, ctx, ownership), args[0], removeMember is DecimalMember, ctx));
                                if (!match)
                                    continue;
                                batch.Release(ownership, list.RemoveAt(i, now), removeMember, rowId);
                                NSGetterEvaluator.InvalidateStoredEnumeration(rowId, ctx);
                                return;
                            }
                            return;
                        default:
                            throw new NSGetterRuntimeError($"Unsupported list mutation '{mutation}'.");
                    }
                });
            }

            /// <summary>
            /// The id of the entry whose P108 key equals <paramref name="value"/>'s:
            /// its value id for Class entries, so a new detached value matches none.
            /// The closed entry member decides, so a generic bound to a Class
            /// compares by identity too.
            /// </summary>
            private string? FindSetEntry(
                NeoWriteBatch batch,
                NeoWriteBatch.PendingList list,
                object? value,
                string? referenceId,
                NSGetterEvaluator.Context ctx)
            {
                JsonMember member = entryMember ?? MemberFromTypeInfo(entryTypeInfo);
                return list.FindSetEntry(value, member, batch.Plan, ctx, referenceId, Declaration);
            }
        }

        private sealed class NeoLookupSetWriteTarget : NeoResolvedCollectionTarget, INeoPlanCallback
        {
            private readonly NeoWritePlan? preparedPlan;
            private readonly LookupTypeInfo typeInfo;
            // The stored member when it is an Enum: its array holds option ids, no rows.
            private readonly EnumMember? optionMember;
            // The row a leaf commit stored and the context that wrote it, for Run.
            private ArrayMemberValue? committedRow;
            private NSGetterEvaluator.Context? committedContext;

            public NeoLookupSetWriteTarget(string rowId, LookupTypeInfo typeInfo, NeoValueOwnership ownership, NeoWritePlan? preparedPlan = null,
                EnumMember? optionMember = null)
                : base(rowId, ownership)
            {
                this.preparedPlan = preparedPlan;
                this.typeInfo = typeInfo;
                this.optionMember = optionMember;
            }

            public override void Mutate(
                NeoClient client,
                string mutation,
                object?[] args,
                bool reference,
                NSGetterEvaluator.Context ctx)
            {
                if (mutation == CollectionMutationKind.Add && args[0] is NSSlotReference added)
                    args[0] = AddedReferenceId(client, rowId, typeInfo, ownership, added, ctx);
                if (optionMember is not null && preparedPlan is null && TryMutateOptionLeaf(client, mutation, args, ctx))
                    return;
                MutateThroughPlan(client, mutation, args, ctx);
            }

            // Apart from Mutate so a leaf write does not allocate this closure.
            private void MutateThroughPlan(NeoClient client, string mutation, object?[] args, NSGetterEvaluator.Context ctx)
            {
                WriteCollection(client, rowId, preparedPlan, batch =>
                {
                    EnsureWritableRow(client, rowId, ownership);
                    if (mutation == CollectionMutationKind.Clear)
                    {
                        if (!batch.CanSkipClear<ArrayMemberValue>(ownership, rowId))
                            batch.List(ownership, rowId, ctx, this).Clear(NeoTimestamp.Now());
                        NSGetterEvaluator.StoredSetRemoval(rowId, ctx, null);
                        return;
                    }
                    NeoWriteBatch.PendingList list = batch.List(ownership, rowId, ctx, this);
                    NeoTimestamp now = NeoTimestamp.Now();
                    switch (mutation)
                    {
                        case CollectionMutationKind.Add:
                            {
                                string selectionId = ResolveLookupSelectionId(client, typeInfo, args[0], ctx);
                                int count = list.Count;
                                list.AddSetEntry(selectionId, now);
                                if (list.Count != count)
                                    NSGetterEvaluator.InvalidateStoredEnumeration(rowId, ctx);
                                return;
                            }
                        case CollectionMutationKind.Remove:
                            {
                                string selectionId = ResolveLookupSelectionId(client, typeInfo, args[0], ctx);
                                if (list.RemoveSetEntry(selectionId, now))
                                    NSGetterEvaluator.StoredSetRemoval(rowId, ctx, selectionId);
                                return;
                            }
                        default:
                            throw new NSGetterRuntimeError($"Unsupported lookup set mutation '{mutation}'.");
                    }
                });
            }

            /// <summary>
            /// Commits a mutation of a stored Enum set as a leaf when the plan
            /// it replaces would commit at once, outside any held batch. Its
            /// ids name options, not rows, so no placement or entry changes.
            /// False, having written nothing, when the write needs the plan.
            /// </summary>
            private bool TryMutateOptionLeaf(NeoClient client, string mutation, object?[] args, NSGetterEvaluator.Context ctx)
            {
                if (mutation is not (CollectionMutationKind.Add or CollectionMutationKind.Remove or CollectionMutationKind.Clear)
                    || typeInfo.collectionMemberId is not null
                    || typeInfo.entryTypeInfo.type != MemberKind.Enum
                    || client.ScriptWriteBatch(rowId) is not null
                    || client.PendingScriptWrites?.HasCollection(rowId) == true)
                    return false;
                EnsureWritableRow(client, rowId, ownership);
                if (!client.TryGetCommittedOverlaidValue(ownership, rowId, out ArrayMemberValue? current))
                    return false;
                string[] ids = current.value ?? Array.Empty<string>();
                string? selectionId = null;
                string[] nextIds;
                switch (mutation)
                {
                    case CollectionMutationKind.Add:
                        {
                            selectionId = ResolveLookupSelectionId(client, typeInfo, args[0], ctx);
                            // A present option writes nothing, as the plan does.
                            if (HoldsOption(ids, selectionId))
                                return true;
                            nextIds = new string[ids.Length + 1];
                            Array.Copy(ids, nextIds, ids.Length);
                            nextIds[ids.Length] = selectionId;
                            break;
                        }
                    case CollectionMutationKind.Remove:
                        {
                            selectionId = ResolveLookupSelectionId(client, typeInfo, args[0], ctx);
                            // An absent option writes nothing, as the plan does.
                            if (!HoldsOption(ids, selectionId))
                                return true;
                            // Only a hit needs the position the copy skips.
                            int index = Array.IndexOf(ids, selectionId);
                            nextIds = new string[ids.Length - 1];
                            Array.Copy(ids, nextIds, index);
                            Array.Copy(ids, index + 1, nextIds, index, ids.Length - index - 1);
                            break;
                        }
                    default:
                        if (current.value is { Length: 0 })
                            return false; // The plan decides whether an inherited default needs a pin.
                        nextIds = Array.Empty<string>();
                        break;
                }
                var next = (ArrayMemberValue)client.CloneRowForWrite(current, sharesArrayEntries: true);
                next.value = nextIds;
                next.updatedAt = NeoTimestamp.Now();
                if (!client.CanCommitOptionArrayLeaf(ownership, current, next, optionMember!))
                    return false;
                if (selectionId is not null)
                    MoveOptionIndex(ids, nextIds, selectionId, mutation == CollectionMutationKind.Add);
                if (mutation == CollectionMutationKind.Add)
                    NSGetterEvaluator.InvalidateStoredEnumeration(rowId, ctx);
                else
                    NSGetterEvaluator.StoredSetRemoval(rowId, ctx, selectionId);
                committedRow = next;
                committedContext = ctx;
                try
                {
                    client.CommitOptionArrayLeaf(ownership, next, this);
                }
                finally
                {
                    committedRow = null;
                    committedContext = null;
                }
                return true;
            }

            // The plan's commit callback: refresh the writer's cached row.
            void INeoPlanCallback.Run() =>
                NSGetterEvaluator.RefreshCachedRowAfterWrite(committedRow!, committedContext!, ownership);

            // The indexes of the long stored selections scripts wrote last,
            // each in the slot of its array's identity hash. A target lives
            // for one write, so it cannot hold one. An index names its array,
            // so a slot another array took rebuilds. Unlocked, like the IR's
            // other caches: evaluation is single-threaded. They hold option
            // ids only, so nothing here keeps a client.
            private const int OptionIndexSlots = 256;
            private const int OptionIndexShift = 24;
            private static readonly NeoOptionIndex?[] optionIndexes = new NeoOptionIndex?[OptionIndexSlots];

            private static ref NeoOptionIndex? OptionIndexSlot(string[] ids) =>
                ref optionIndexes[(int)((uint)RuntimeHelpers.GetHashCode(ids) * 2654435769u >> OptionIndexShift)];

            private static bool HoldsOption(string[] ids, string optionId)
            {
                if (ids.Length < NeoOptionIndex.MinimumLength)
                    return Array.IndexOf(ids, optionId) >= 0;
                ref NeoOptionIndex? slot = ref OptionIndexSlot(ids);
                if (!ReferenceEquals(slot?.Ids, ids))
                    slot = new NeoOptionIndex(ids);
                return slot!.Holds(optionId);
            }

            /// <summary>
            /// Hands the index of <paramref name="previous"/> to the array
            /// about to replace it, so a run of writes builds it once.
            /// </summary>
            private static void MoveOptionIndex(string[] previous, string[] next, string optionId, bool added)
            {
                if (previous.Length < NeoOptionIndex.MinimumLength)
                    return;
                ref NeoOptionIndex? slot = ref OptionIndexSlot(previous);
                NeoOptionIndex? index = slot;
                if (!ReferenceEquals(index?.Ids, previous))
                    return;
                slot = null;
                if (index!.MoveTo(next, optionId, added) && next.Length >= NeoOptionIndex.MinimumLength)
                    OptionIndexSlot(next) = index;
            }
        }

        private sealed class NeoDictionaryWriteTarget : NeoResolvedCollectionTarget
        {
            private readonly NeoWritePlan? preparedPlan;
            private readonly TypeInfo entryTypeInfo;
            private readonly JsonMember? entryMember;

            public NeoDictionaryWriteTarget(string rowId, TypeInfo entryTypeInfo, JsonMember? entryMember, NeoValueOwnership ownership, NeoWritePlan? preparedPlan = null)
                : base(rowId, ownership)
            {
                this.preparedPlan = preparedPlan;
                this.entryTypeInfo = entryTypeInfo;
                this.entryMember = entryMember;
            }

            public override void Mutate(
                NeoClient client,
                string mutation,
                object?[] args,
                bool reference,
                NSGetterEvaluator.Context ctx)
            {
                switch (mutation)
                {
                    case CollectionMutationKind.Add:
                        Set(
                            client,
                            args[0],
                            args[1],
                            ctx, add: true);
                        return;
                    case CollectionMutationKind.Remove:
                        Remove(
                            client,
                            args[0],
                            ctx);
                        return;
                    case CollectionMutationKind.Clear:
                        Clear(client, ctx);
                        return;
                    default:
                        throw new NSGetterRuntimeError($"Unsupported dictionary mutation '{mutation}'.");
                }
            }

            public void Set(
                NeoClient client,
                object? candidate,
                object? value,
                NSGetterEvaluator.Context ctx, bool add = false)
            {
                if (value is RuntimeTuple tuple)
                {
                    // P223. The entry's own tuple keeps its lists (neo-compose#3257).
                    string? existingId = client.TryGetValue(ownership, rowId, out ObjectMemberValue? parent)
                        && parent.value is { } entries
                        && NSGetterEvaluator.StoredDictionaryKey(parent, ownership, candidate, ctx, out _) is { } canonicalKey
                        && entries.TryGetValue(canonicalKey, out var entryId) ? entryId : null;
                    NeoGeneratedTypesSupport.RefuseOwnedTupleCollections(client, tuple, ctx, ownership, existingId, rowId);
                    value = NSGetterEvaluator.ResolveStoredCollection(value, ctx);
                }
                string? candidateId = TryGetClassValueReferenceId(value, entryTypeInfo, ctx, out string? id) ? id : null;
                // A detached slot's list attaches before staging, so the entry can share its row.
                if (candidateId is null && IsCollectionWrite(entryTypeInfo, ctx))
                    value = NSGetterEvaluator.AttachDetachedCollection(value, ctx);
                client.CommitLetGoCollections(value, ctx);
                if (client.HasPendingScriptWrites && IsCollectionWrite(entryTypeInfo, ctx)
                    && client.TryGetValue(ownership, rowId, out ObjectMemberValue? previous)
                    && NSGetterEvaluator.StoredDictionaryKey(previous, ownership, candidate, ctx, out _) is { } previousKey
                    && previous.value?.TryGetValue(previousKey, out var previousId) == true)
                    client.ObserveScriptWrites(previousId);
                WriteCollection(client, rowId, preparedPlan, batch =>
                {
                    EnsureWritableRow(client, rowId, ownership);
                    NeoWritePlan plan = batch.Plan;
                    NeoTimestamp now = NeoTimestamp.Now();
                    // A value replaces an existing entry's row in place, which
                    // leaves the dictionary as it is; only a new entry changes it.
                    NeoWriteBatch.PendingCollection? pending = batch.Collection(ownership, rowId);
                    MemberValue? current = pending?.Row;
                    if (current is null && !plan.TryGet(ownership, rowId, out current))
                        throw new NSGetterRuntimeError($"Missing dictionary row '{rowId}'.");
                    JsonMember entryMember = this.entryMember
                        ?? (pending is not null ? EntryMember(batch, pending, entryTypeInfo) : EntryMember(client, current!, entryTypeInfo));
                    var row = (ObjectMemberValue)current!;
                    var declaration = (pending?.CollectionMember ?? Declaration) as DictionaryMember;
                    if (declaration is null && client.TryInferMemberForValueId(rowId, out var placedMember))
                        declaration = placedMember as DictionaryMember;
                    string? existingKey = NSGetterEvaluator.StoredDictionaryKey(row, ownership, candidate, ctx, out var equalityIndex, declaration);
                    if (add && existingKey is not null)
                    {
                        if (declaration?.keyMemberId is not null)
                            throw NeoHashingErrors.DuplicateKey(NSGetterEvaluator.PayloadText(candidate, NSGetterEvaluator.DictionaryKeyType(declaration, client, row), ctx));
                        throw NeoHashingErrors.DuplicateKey(NSGetterEvaluator.DictionaryKeyText(declaration?.keyEnumId, ToStringKey(candidate, "Dictionary Add key"), ctx));
                    }
                    int? candidateHash = equalityIndex?.ProbeHash;
                    object? candidateValue = equalityIndex?.ProbeValue;
                    string key = existingKey ?? (declaration?.keyMemberId is not null
                        ? NeoGeneratedTypesSupport.MaterializeDictionaryKey(plan, ownership, row, declaration, candidate, ctx)
                        : ToStringKey(candidate, "Dictionary assignment key"));
                    // A reference entry selects its target; only an owned one adopts it.
                    string? referenceId = entryMember is LookupMember ? null : candidateId;
                    if (referenceId is not null)
                        RequireInterfaceSlotAdmits(client, entryMember, referenceId, rowId, null);
                    string? existingId = ((ObjectMemberValue)current!).value?.TryGetValue(key, out var boundId) == true ? boundId : null;
                    // P127 §8.1. An entry takes an unplaced graph's collection, or lets
                    // go of a row another slot holds, as a field does.
                    if (referenceId is null && entryMember is not LookupMember)
                        switch (ResolveSlotWrite(client, entryMember, value, ownership, current!.id, existingId, ctx, out string? sharedId))
                        {
                            case SlotWrite.Share:
                                referenceId = sharedId;
                                break;
                            case SlotWrite.Release:
                                referenceId = CreateReleasedEntryRow(plan, client, ownership, entryMember, value,
                                    CollectionRowEnv(client, current, declaration), $"[{key}]", rowId, ctx);
                                break;
                        }
                    // A new key takes a stored collection by reference just as
                    // List.Add does. A replacement keeps the existing slot.
                    if (existingId is null && referenceId is null && entryMember is ListMember or DictionaryMember
                        && TryGetInsertionReferenceId(entryMember, value, ctx, out string? collectionId))
                        referenceId = collectionId;
                    if (existingId is not null && client.TryGetValue(existingId, out MemberValue? existing))
                    {
                        if (referenceId is null)
                        {
                            string? sourceId = null;
                            if (entryMember is ListMember or DictionaryMember
                                && TryGetValueReferenceId(value, ctx, out sourceId) && sourceId == existingId)
                                return;
                            var targetEnv = CollectionRowEnv(client, current, declaration);
                            var assignedCollection = value;
                            if (sourceId is not null)
                                value = NSGetterEvaluator.CopiedCollectionContents(value!, ctx);
                            Action? releasedBox = NSGetterEvaluator.PrepareReplacedBox(existing, value, ctx, ownership, plan.HeldBy);
                            var next = CreateValueRow(
                                plan, client,
                                ownership,
                                entryMember,
                                value,
                                existingId,
                                existing.createdAt,
                                now,
                                ctx,
                                targetEnv,
                                NeoGeneratedTypesSupport.CollectionInsertion.Assignment(entryMember, plan, ctx, ownership, existingId),
                                $"[{key}]", rowId);
                            // Retention can retarget aliases immediately in a held batch. Validate the incoming row first.
                            NSGetterEvaluator.PrepareAssignedCollectionAlias(plan, ctx, ownership, existingId, entryMember, assignedCollection, targetEnv, entryReplacement: next);
                            next.classId = next.valueType is null ? existing.classId : null;
                            ShadowAuthoredRow(plan, client, ownership, rowId);
                            StoreReplacedRow(plan, client, ownership, next, entryMember, ctx, releasedBox, pending);
                            NSGetterEvaluator.StoredDictionaryChanged(rowId, ctx);
                            return;
                        }
                        string replacementId = ImportClassValueReference(
                            plan, client,
                            ownership,
                            referenceId,
                            ctx,
                            existingId,
                            current!.id, key);
                        if (replacementId == existingId)
                            return;
                        client.RestampAdoptedValue(plan, ownership, replacementId, entryMember, current!, allocations: ctx.allocationTracker);
                        batch.AfterCommit(() => ctx.allocationTracker.RegisterConstructedParent(
                            replacementId,
                            rowId));
                        NeoWriteBatch.PendingDictionary replaced = batch.Dictionary(ownership, rowId, ctx, this);
                        PlaceEntry(batch, replaced, replacementId);
                        batch.Release(ownership, existingId, entryMember, rowId);
                        batch.Gain(ownership, replacementId, rowId);
                        // The pending row changes in place, which a failed
                        // mutation can't undo, so it changes last.
                        Change(replaced, key, replacementId, now);
                        NSGetterEvaluator.StoredDictionaryChanged(rowId, ctx);
                        return;
                    }
                    string childId;
                    if (referenceId is not null)
                    {
                        childId = ImportClassValueReference(
                            plan, client,
                            ownership,
                            referenceId,
                            ctx,
                            ReplayedDestination(plan, client, referenceId),

                            destinationParentId: current!.id, destinationKey: key);
                        client.RestampAdoptedValue(plan, ownership, childId, entryMember, current!, allocations: ctx.allocationTracker);
                        string importedId = childId;
                        batch.AfterCommit(() => ctx.allocationTracker.RegisterConstructedParent(
                            importedId,
                            rowId));
                    }
                    else
                    {
                        childId = NeoGeneratedTypesSupport.NewRowId();
                        plan.Set(ownership, CreateValueRow(
                            plan, client,
                            ownership,
                            entryMember,
                            value,
                            childId,
                            now,
                            now,
                            ctx,
                            CollectionRowEnv(client, current, declaration),
                            entryMember is ListMember or DictionaryMember
                                ? new NeoGeneratedTypesSupport.CollectionInsertion(plan, ctx, ownership) : null, path: $"[{key}]", pathContainerId: rowId));
                    }
                    NeoWriteBatch.PendingDictionary dictionary = batch.Dictionary(ownership, rowId, ctx, this);
                    PlaceEntry(batch, dictionary, childId);
                    batch.Gain(ownership, childId, rowId);
                    Change(dictionary, key, childId, now);
                    if (declaration?.keyMemberId is not null)
                    {
                        NeoTypeSources.PlaceCreatedUnder(client, plan, rowId, dictionary.Row, declaration, key);
                        batch.Gain(ownership, key, rowId);
                        equalityIndex?.PendingEntries.Add(key);
                    }
                    NSGetterEvaluator.InvalidateStoredEnumeration(rowId, ctx);
                    if (equalityIndex is { Valid: true })
                    {
                        equalityIndex.Add(key, candidateValue, candidateHash);
                        NSGetterEvaluator.PreserveStoredEquality(equalityIndex, dictionary.Row, plan);
                    }
                });
            }

            private static void Change(NeoWriteBatch.PendingDictionary dictionary, string key, string id, NeoTimestamp now) => dictionary.Set(key, id, now);

            private void Remove(
                NeoClient client,
                object? candidate,
                NSGetterEvaluator.Context ctx)
            {
                WriteCollection(client, rowId, preparedPlan, batch =>
                {
                    EnsureWritableRow(client, rowId, ownership);
                    NeoWriteBatch.PendingDictionary dictionary = batch.Dictionary(ownership, rowId, ctx, this);
                    // A target can supply its entry member without resolving the
                    // pending collection. Releasing a key needs the owner too.
                    batch.ResolveMembers(dictionary);
                    var row = (ObjectMemberValue)dictionary.Row;
                    string? matched = NSGetterEvaluator.StoredDictionaryKey(row, ownership, candidate, ctx, out var equalityIndex, dictionary.CollectionMember as DictionaryMember);
                    if (matched is null)
                        return;
                    string key = matched;
                    if (!row.value!.TryGetValue(key, out var removedId))
                        return;
                    batch.Release(ownership, removedId, entryMember ?? EntryMember(batch, dictionary, entryTypeInfo), rowId);
                    if (client.TryResolveDictionaryKeyMember(dictionary.CollectionMember, row) is { } keyMember)
                        batch.Release(ownership, key, keyMember, rowId);
                    dictionary.Remove(key, NeoTimestamp.Now());
                    NSGetterEvaluator.StoredDictionaryChanged(rowId, ctx);
                    equalityIndex?.Remove(key);
                    NSGetterEvaluator.PreserveStoredEquality(equalityIndex, row, batch.Plan);
                });
            }

            private void Clear(
                NeoClient client,
                NSGetterEvaluator.Context ctx)
            {
                WriteCollection(client, rowId, preparedPlan, batch =>
                {
                    EnsureWritableRow(client, rowId, ownership);
                    if (batch.CanSkipClear<ObjectMemberValue>(ownership, rowId))
                    {
                        NSGetterEvaluator.StoredDictionaryChanged(rowId, ctx);
                        return;
                    }
                    NeoWriteBatch.PendingDictionary dictionary = batch.Dictionary(ownership, rowId, ctx, this);
                    // A target can supply its entry member without resolving the
                    // pending collection. Releasing a key needs the owner too.
                    batch.ResolveMembers(dictionary);
                    var row = (ObjectMemberValue)dictionary.Row;
                    JsonMember releaseMember = entryMember ?? EntryMember(batch, dictionary, entryTypeInfo);
                    foreach (string removedId in row.value!.Values)
                        batch.Release(ownership, removedId, releaseMember, rowId);
                    if (client.TryResolveDictionaryKeyMember(dictionary.CollectionMember, row) is { } keyMember)
                    {
                        foreach (string removedKey in row.value.Keys)
                            batch.Release(ownership, removedKey, keyMember, rowId);
                    }
                    dictionary.Clear(NeoTimestamp.Now());
                    NSGetterEvaluator.StoredDictionaryChanged(rowId, ctx);
                    NSGetterEvaluator.InvalidateStoredEquality(client, ownership, rowId);
                });
            }
        }

        private enum ForPhase
        {
            Initializer,
            Condition,
            Body,
            Iterator,
        }

        private abstract class LoopExecutionState
        {
            private string? bindingId;
            private bool hadPreviousBinding;
            private object? previousBinding;
            private bool readOnly;
            private NeoScriptScope? bodyScope;
            private NeoScriptScopeLayout? bodyLayout;
            private bool bodyLocalsKnown;
            private bool bodyDeclaresLocals;
            private bool bindingRestored;

            /// <summary>
            /// The enclosing immediate frame's expression context, which the
            /// loop's expressions and body reuse; null in a deferred frame.
            /// </summary>
            internal NSGetterEvaluator.Context? ImmediateContext;

            // A foreach binding, whose cached slot finds the binding
            // without hashing its id.
            private LoopBinding? loopBinding;

            protected LoopExecutionState(
                string? bindingId,
                NeoScriptScope scope,
                bool readOnly = false,
                LoopBinding? loopBinding = null) =>
                Begin(bindingId, scope, readOnly, loopBinding);

            /// <summary>
            /// Starts a run. A reused state keeps what describes its
            /// instruction's body, which never changes.
            /// </summary>
            /// <param name="loopBinding">The declaration <paramref name="bindingId"/> names, if any.</param>
            protected void Begin(
                string? bindingId,
                NeoScriptScope scope,
                bool readOnly = false,
                LoopBinding? loopBinding = null)
            {
                this.bindingId = bindingId;
                this.loopBinding = loopBinding;
                if (loopBinding is not null)
                    hadPreviousBinding = scope.TryGetValue(loopBinding, out previousBinding);
                else
                    hadPreviousBinding = bindingId is not null && scope.TryGetValue(bindingId, out previousBinding);
                this.readOnly = readOnly;
                bindingRestored = false;
                if (readOnly && bindingId is not null)
                {
                    MarkReadOnlyBinding(
                        scope,
                        bindingId,
                        "Cannot assign to a read-only foreach iterator binding.");
                }
            }

            /// <summary>
            /// The scope the body runs in. A body without locals runs in the
            /// loop's scope, as other blocks do; one with locals gets a
            /// pooled block that <see cref="RestoreBinding"/> returns.
            /// </summary>
            internal NeoScriptScope EnsureBodyScope(
                NeoScriptScope parentScope,
                Instruction[] body,
                ref NeoScriptScopeLayout? layout)
            {
                if (bodyScope is not null)
                    return bodyScope;
                if (!bodyLocalsKnown)
                {
                    bodyDeclaresLocals = NeoScriptScopeLayout.DeclaresLocals(body);
                    bodyLocalsKnown = true;
                }
                if (!bodyDeclaresLocals)
                    return parentScope;
                bodyLayout = layout ??= new NeoScriptScopeLayout(null, body);
                bodyScope = bodyLayout.RentScope();
                bodyScope.BindBlock(parentScope);
                return bodyScope;
            }

            /// <summary>
            /// Clears the body's own locals. The body scope itself is kept:
            /// rebuilding it per iteration only allocated.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal void ResetBodyScope() => bodyScope?.ResetLocals();

            /// <summary>
            /// A paused run keeps its body scope for its continuation, so
            /// the layout stops pooling it.
            /// </summary>
            internal void DetachBodyScope()
            {
                if (bodyScope is not null)
                    bodyLayout!.AbandonScope(bodyScope);
            }

            internal void RestoreBinding(NeoScriptScope scope)
            {
                // A parked state outlives the client the context belongs to.
                ImmediateContext = null;
                if (bindingRestored)
                    return;
                bindingRestored = true;
                if (bodyScope is not null)
                {
                    bodyLayout!.ReturnScope(bodyScope);
                    bodyScope = null;
                }
                if (readOnly && bindingId is not null)
                {
                    UnmarkReadOnlyBinding(scope, bindingId);
                }
                if (bindingId is null)
                    return;
                if (hadPreviousBinding)
                {
                    scope[bindingId] = previousBinding;
                    // A reused state must not keep the value alive.
                    previousBinding = null;
                }
                else if (loopBinding is not null)
                {
                    scope.Remove(loopBinding);
                }
                else
                {
                    scope.Remove(bindingId);
                }
            }
        }

        private sealed class WhileExecutionState : LoopExecutionState
        {
            private NeoScriptExecutionOptions? options;
            // Only an instruction that cannot suspend gets the shared
            // state, which it keeps: it records nothing.
            private bool renewsExpressionState;

            internal WhileExecutionState(
                WhileInstruction instruction,
                NeoScriptScope scope,
                NeoScriptExecutionOptions? options)
                : base(null, scope)
            {
                Instruction = instruction;
                Start(options);
            }

            /// <summary>Starts another run of the same instruction.</summary>
            internal void Begin(NeoScriptScope scope, NeoScriptExecutionOptions? options)
            {
                Begin(null, scope);
                Start(options);
            }

            [System.Diagnostics.CodeAnalysis.MemberNotNull(nameof(ExpressionState))]
            private void Start(NeoScriptExecutionOptions? options)
            {
                this.options = options;
                CheckCondition = Instruction is not DoWhileInstruction;
                ExpressionState = ExpressionResumeState.ForInstruction(Instruction, options);
                renewsExpressionState = !ReferenceEquals(ExpressionState, ExpressionResumeState.Immediate);
            }

            internal WhileInstruction Instruction
            {
                get;
            }
            internal bool CheckCondition
            {
                get; private set;
            }
            // Set while the condition runs, so RunWhile's handler knows
            // a suspension came from it rather than the body.
            internal bool InCondition;
            internal ExpressionResumeState ExpressionState
            {
                get; private set;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal void NextCondition()
            {
                CheckCondition = true;
                if (renewsExpressionState)
                    ExpressionState = ExpressionResumeState.ForInstruction(Instruction, options);
            }

            /// <summary>
            /// Drops the finished run's options and resume state: the
            /// instruction outlives the client they belong to.
            /// </summary>
            internal void Park()
            {
                options = null;
                ExpressionState = ExpressionResumeState.Immediate;
            }
        }

        private sealed class ForExecutionState : LoopExecutionState
        {
            private NeoScriptExecutionOptions? options;
            // Only an instruction that cannot suspend gets the shared
            // state, which it keeps: it records nothing.
            private bool renewsExpressionState;

            internal ForExecutionState(
                ForInstruction instruction,
                NeoScriptScope scope,
                NeoScriptExecutionOptions? options)
                : base(instruction.initializer.id, scope)
            {
                Instruction = instruction;
                Start(options);
            }

            internal ForInstruction Instruction
            {
                get;
            }

            /// <summary>Starts another run of the same instruction.</summary>
            internal void Begin(NeoScriptScope scope, NeoScriptExecutionOptions? options)
            {
                Begin(Instruction.initializer.id, scope);
                Start(options);
            }

            [System.Diagnostics.CodeAnalysis.MemberNotNull(nameof(ExpressionState))]
            private void Start(NeoScriptExecutionOptions? options)
            {
                this.options = options;
                Phase = ForPhase.Initializer;
                ExpressionState = ExpressionResumeState.ForInstruction(Instruction, options);
                renewsExpressionState = !ReferenceEquals(ExpressionState, ExpressionResumeState.Immediate);
            }
            internal ForPhase Phase
            {
                get; private set;
            }
            internal ExpressionResumeState ExpressionState
            {
                get; private set;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal void MoveTo(ForPhase phase)
            {
                Phase = phase;
                if (renewsExpressionState)
                    ExpressionState = ExpressionResumeState.ForInstruction(Instruction, options);
            }

            /// <summary>
            /// Drops the finished run's options and resume state: the
            /// instruction outlives the client they belong to.
            /// </summary>
            internal void Park()
            {
                options = null;
                ExpressionState = ExpressionResumeState.Immediate;
            }
        }

        private sealed class ForEachExecutionState : LoopExecutionState
        {
            internal ForEachExecutionState(
                ForEachInstruction instruction,
                NeoScriptScope scope,
                NeoScriptExecutionOptions? options)
                : base(instruction.binding.id, scope, readOnly: true, instruction.binding)
            {
                Instruction = instruction;
                ExpressionState = ExpressionResumeState.ForInstruction(Instruction, options);
            }

            internal ForEachInstruction Instruction
            {
                get;
            }
            internal ExpressionResumeState ExpressionState
            {
                get; private set;
            }

            /// <summary>Starts another run of the same instruction.</summary>
            internal void Begin(NeoScriptScope scope, NeoScriptExecutionOptions? options)
            {
                Begin(Instruction.binding.id, scope, readOnly: true, Instruction.binding);
                ExpressionState = ExpressionResumeState.ForInstruction(Instruction, options);
                Index = 0;
            }

            internal object? Cursor;
            internal bool CursorAcquired;
            // A reused state keeps its snapshot buffers.
            internal readonly NSGetterEvaluator.CollectionSnapshot Snapshot = new();

            /// <summary>
            /// Drops what the finished run held: its resume state must not
            /// outlive it. A stored list's entries stay for the next run of
            /// this site, which takes them again only while no row changed.
            /// </summary>
            internal void Park()
            {
                Snapshot.Clear(keep: true);
                ExpressionState = ExpressionResumeState.Immediate;
            }
            internal int Index;
        }

        private sealed class ExpressionResumeState
        {
            /// <summary>
            /// The shared non-recording state for immediate frames. It never
            /// stores or counts anything, so one instance serves every frame.
            /// </summary>
            internal static readonly ExpressionResumeState Immediate = CreateImmediate();

            private Dictionary<string, CachedFunctionResult>? results;
            private Dictionary<string, int>? invocationCounts;
            private bool recording = true;

            private static ExpressionResumeState CreateImmediate()
            {
                var state = new ExpressionResumeState();
                state.DisableRecording();
                return state;
            }

            /// <summary>
            /// A recording state for an instruction that may suspend its
            /// frame; the shared immediate state otherwise.
            /// </summary>
            internal static ExpressionResumeState ForInstruction(
                Instruction instruction,
                NeoScriptExecutionOptions? options) =>
                options?.AllowDeferredFunctionCalls == true && instruction.MayCall
                    ? new ExpressionResumeState()
                    : Immediate;

            internal void DisableRecording() => recording = false;

            /// <summary>Whether this frame keeps results for a resume.</summary>
            internal bool Recording => recording;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal void BeginInstructionAttempt()
            {
                invocationCounts?.Clear();
            }

            internal string NextInvocationKey(string callSiteId)
            {
                if (!recording)
                    return callSiteId;
                invocationCounts ??= new();
                invocationCounts.TryGetValue(callSiteId, out int occurrence);
                invocationCounts[callSiteId] = occurrence + 1;
                return callSiteId + "\n" + occurrence;
            }

            internal bool TryGet(
                string callSiteId,
                out object? value,
                out Exception? error)
            {
                if (recording && results is not null && results.TryGetValue(callSiteId, out CachedFunctionResult cached))
                {
                    value = cached.Value;
                    error = cached.Error;
                    return true;
                }
                value = null;
                error = null;
                return false;
            }

            internal void StoreValue(string callSiteId, object? value)
            {
                if (!recording)
                    return;
                NSGetterEvaluator.TemporaryLists.Forget(value);
                results ??= new();
                results[callSiteId] = new CachedFunctionResult(value, null);
            }

            internal void StoreError(string callSiteId, Exception error)
            {
                if (!recording)
                    return;
                results ??= new();
                results[callSiteId] = new CachedFunctionResult(null, error);
            }

            private readonly struct CachedFunctionResult
            {
                internal CachedFunctionResult(object? value, Exception? error)
                {
                    Value = value;
                    Error = error;
                }

                internal object? Value
                {
                    get;
                }
                internal Exception? Error
                {
                    get;
                }
            }
        }

    }

    internal sealed class NeoFunctionCallSuspended : Exception
    {
        internal NeoFunctionCallSuspended(
            string resumeKey,
            string memberId,
            NeoScriptExecutionResult execution)
        {
            ResumeKey = resumeKey;
            MemberId = memberId;
            Execution = execution;
        }

        internal string ResumeKey
        {
            get;
        }
        internal string MemberId
        {
            get;
        }
        internal NeoScriptExecutionResult Execution
        {
            get;
            set;
        }
    }

    internal sealed class NeoScriptExecutionOptions
    {
        private readonly NeoClient client;
        private readonly Action<string> warning;
        private readonly string? propertyMemberId;
        internal bool AllowDeferredFunctionCalls
        {
            get;
        }
        internal bool CancelContinuationOnDeferredDisposal
        {
            get;
        }

        private NeoScriptExecutionOptions(
            NeoClient client,
            Action<string> warning,
            string? propertyMemberId,
            bool allowDeferredFunctionCalls,
            bool cancelContinuationOnDeferredDisposal)
        {
            this.client = client;
            this.warning = warning;
            this.propertyMemberId = propertyMemberId;
            AllowDeferredFunctionCalls = allowDeferredFunctionCalls;
            CancelContinuationOnDeferredDisposal =
                cancelContinuationOnDeferredDisposal;
        }

        internal static NeoScriptExecutionOptions ForDialogue(
            NeoClient client,
            INeoDialogueLogger? logger)
        {
            return new NeoScriptExecutionOptions(
                client,
                logger is null
                    ? UnityEngine.Debug.LogWarning
                    : logger.LogWarning,
                null,
                allowDeferredFunctionCalls: true,
                cancelContinuationOnDeferredDisposal: false);
        }

        /// <summary>The options a property setter runs with when its caller has none.</summary>
        internal static NeoScriptExecutionOptions ForUnityProperty(NeoClient client, string memberId) =>
            (client.unityPropertyScriptExecutionOptions ??= new NeoScriptExecutionOptions(
                client,
                UnityEngine.Debug.LogWarning,
                null,
                allowDeferredFunctionCalls: true,
                cancelContinuationOnDeferredDisposal: false))
            .ForProperty(memberId);

        internal static NeoScriptExecutionOptions ForDirectFunction(
            NeoClient client) =>
            client.directFunctionScriptExecutionOptions ??= new NeoScriptExecutionOptions(
                client,
                UnityEngine.Debug.LogWarning,
                null,
                allowDeferredFunctionCalls: true,
                cancelContinuationOnDeferredDisposal: true);

        /// <summary>
        /// Immediate options carry no per-call state, so one instance per
        /// client serves every immediate frame and lets them share the
        /// cached expression handlers.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static NeoScriptExecutionOptions ForImmediate(NeoClient client) =>
            client.immediateScriptExecutionOptions ?? CreateImmediate(client);

        // Out of line so ForImmediate's cached read inlines.
        private static NeoScriptExecutionOptions CreateImmediate(NeoClient client) =>
            client.immediateScriptExecutionOptions = new NeoScriptExecutionOptions(
                client,
                UnityEngine.Debug.LogWarning,
                null,
                allowDeferredFunctionCalls: false,
                cancelContinuationOnDeferredDisposal: false);

        internal NeoClient Client => client;

        /// <summary>
        /// Expression handlers for immediate frames executing with these
        /// options. Built once by the executor; see
        /// <see cref="NeoScriptExecutor"/>'s expression context construction.
        /// </summary>
        internal NSGetterEvaluator.Context.ExpressionHandlers? immediateHandlers;

        // Options carry no per-call state, so each property's are built once.
        private Dictionary<string, NeoScriptExecutionOptions>? propertyOptions;
        // A setter called again asks for the same property's.
        private NeoScriptExecutionOptions? lastPropertyOptions;

        internal NeoScriptExecutionOptions ForProperty(string memberId)
        {
            if (lastPropertyOptions is { } last && ReferenceEquals(last.propertyMemberId, memberId))
                return last;
            propertyOptions ??= new Dictionary<string, NeoScriptExecutionOptions>(StringComparer.Ordinal);
            if (!propertyOptions.TryGetValue(memberId, out NeoScriptExecutionOptions? options))
            {
                options = new NeoScriptExecutionOptions(
                    client,
                    warning,
                    memberId,
                    AllowDeferredFunctionCalls,
                    CancelContinuationOnDeferredDisposal);
                propertyOptions.Add(memberId, options);
            }
            lastPropertyOptions = options;
            return options;
        }

        internal NeoScriptExecutionOptions ForFunction(bool deferred)
        {
            if (AllowDeferredFunctionCalls == deferred)
                return this;
            return new NeoScriptExecutionOptions(
                client,
                warning,
                propertyMemberId,
                allowDeferredFunctionCalls: deferred,
                cancelContinuationOnDeferredDisposal:
                    CancelContinuationOnDeferredDisposal);
        }

        internal void WarnDeferred(string functionMemberId)
        {
            if (propertyMemberId is null)
                return;
            string propertyName = client.TryGetMember(
                propertyMemberId, out JsonMember? propertyMember)
                    ? propertyMember.name
                    : propertyMemberId;
            string functionName = client.TryGetMember(
                functionMemberId, out JsonMember? functionMember)
                    ? functionMember.name
                    : functionMemberId;
            warning(
                $"NeoScript property setter '{propertyName}' ({propertyMemberId}) " +
                $"called deferred Function '{functionName}' ({functionMemberId}), " +
                "which did not call Complete/Fail inline. The setter will continue " +
                "asynchronously; any later error will be logged by the Neo Compose SDK.");
        }
    }

    internal enum NeoScriptControlTransfer
    {
        Fallthrough,
        Return,
        Break,
        Continue,
    }

    internal readonly struct NeoScriptExecutionResult
    {
        // Every instruction returns one of these by value, so the shape is
        // one reference: each reference a result stores costs a GC write
        // barrier. Null is the valueless fallthrough, a marker is any other
        // transfer, a failure or a suspension, and anything else is a
        // returned value. Only a return carries a value.
        private readonly object? state;

        private class Marker
        {
        }

        private static readonly Marker ReturnNullState = new();
        private static readonly Marker BreakState = new();
        private static readonly Marker ContinueState = new();
        private static readonly Marker YieldedState = new();
        internal bool IsYielded => ReferenceEquals(state, YieldedState);
        internal static NeoScriptExecutionResult Yielded() => FromState(YieldedState);

        private sealed class FailedState : Marker
        {
            internal readonly Exception failure;

            internal FailedState(Exception failure)
            {
                this.failure = failure;
            }
        }

        /// <summary>A suspended frame's continuation state.</summary>
        private sealed class PausedState : Marker
        {
            internal readonly string? suspendedMemberId;
            internal readonly NeoDeferredFunctionBase? deferred;
            internal readonly DeferredNativeFunctionSuspension? suspension;
            internal readonly Func<object?, NeoScriptExecutionResult>? resume;
            internal readonly Action<Exception>? failureObserver;
            internal readonly Action<Exception>? abandonmentObserver;
            internal readonly Func<Exception, NeoScriptExecutionResult?>? failureRecovery;

            internal PausedState(
                string? suspendedMemberId,
                NeoDeferredFunctionBase? deferred,
                DeferredNativeFunctionSuspension? suspension,
                Func<object?, NeoScriptExecutionResult>? resume,
                Action<Exception>? failureObserver,
                Action<Exception>? abandonmentObserver,
                Func<Exception, NeoScriptExecutionResult?>? failureRecovery)
            {
                this.suspendedMemberId = suspendedMemberId;
                this.deferred = deferred;
                this.suspension = suspension;
                this.resume = resume;
                this.failureObserver = failureObserver;
                this.abandonmentObserver = abandonmentObserver;
                this.failureRecovery = failureRecovery;
            }
        }

        private NeoScriptExecutionResult(object state)
        {
            this.state = state;
        }

        // The constructor's reference field store write-barriers even into a
        // stack temporary. Reading the argument's slot as this one-reference
        // struct copies it without one, for the results every return and
        // loop transfer builds; the result returns in a register.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static NeoScriptExecutionResult FromState(object state) =>
            UnsafeUtility.As<object, NeoScriptExecutionResult>(ref state);

        private PausedState? pausedState => state as PausedState;
        private DeferredNativeFunctionSuspension? suspension => pausedState?.suspension;
        private Func<object?, NeoScriptExecutionResult>? resume => pausedState?.resume;
        private Action<Exception>? failureObserver => pausedState?.failureObserver;
        private Action<Exception>? abandonmentObserver => pausedState?.abandonmentObserver;
        private Func<Exception, NeoScriptExecutionResult?>? failureRecovery => pausedState?.failureRecovery;

        // Every instruction reads these; Mono's size limit would otherwise
        // leave each a call.
        internal bool IsPaused
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => state is PausedState;
        }
        internal NeoScriptControlTransfer Transfer =>
            Returned ? NeoScriptControlTransfer.Return
            : ReferenceEquals(state, BreakState) ? NeoScriptControlTransfer.Break
            : ReferenceEquals(state, ContinueState) ? NeoScriptControlTransfer.Continue
            : NeoScriptControlTransfer.Fallthrough;
        internal bool Returned
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => state is not null && (state is not Marker || ReferenceEquals(state, ReturnNullState));
        }
        internal bool IsBreak
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => ReferenceEquals(state, BreakState);
        }
        internal bool IsContinue
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => ReferenceEquals(state, ContinueState);
        }
        /// <summary>
        /// A return, failure or break: a completed body that stops its loop.
        /// A fallthrough, the common case, answers on the null check.
        /// </summary>
        internal bool EndsLoop
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => state is not null && !ReferenceEquals(state, ContinueState) && state is not PausedState;
        }
        internal bool IsFallthrough
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => state is null or PausedState;
        }
        internal bool IsFailed
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => state is FailedState;
        }
        internal Exception? Failure => (state as FailedState)?.failure;
        internal object? ReturnValue
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => state is Marker ? null : state;
        }
        internal string? SuspendedMemberId => pausedState?.suspendedMemberId;
        internal NeoDeferredFunctionBase? Deferred => pausedState?.deferred;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static NeoScriptExecutionResult Completed(
            bool returned,
            object? returnValue)
        {
            // The valueless fallthrough every block and loop iteration
            // produces is the default result.
            if (!returned)
            {
                if (returnValue is not null)
                    ThrowValuedFallthrough();
                return default;
            }
            return FromState(returnValue ?? ReturnNullState);
        }

        // Out of line so Completed stays inlinable.
        private static void ThrowValuedFallthrough() =>
            throw new ArgumentException("Only a return carries a value.", "returnValue");

        internal static NeoScriptExecutionResult Control(
            NeoScriptControlTransfer transfer)
        {
            if (transfer == NeoScriptControlTransfer.Return)
            {
                throw new ArgumentException(
                    "Return control must carry its value through Completed.",
                    nameof(transfer));
            }
            return transfer switch
            {
                NeoScriptControlTransfer.Break => FromState(BreakState),
                NeoScriptControlTransfer.Continue => FromState(ContinueState),
                _ => default,
            };
        }

        internal static NeoScriptExecutionResult Failed(Exception failure)
        {
            return new NeoScriptExecutionResult(
                new FailedState(failure ?? throw new ArgumentNullException(nameof(failure))));
        }

        internal static NeoScriptExecutionResult Paused(
            string suspendedMemberId,
            NeoDeferredFunctionBase deferred,
            DeferredNativeFunctionSuspension suspension,
            Func<object?, NeoScriptExecutionResult> resume)
        {
            return new NeoScriptExecutionResult(new PausedState(
                suspendedMemberId,
                deferred,
                suspension,
                resume,
                null,
                null,
                null));
        }

        internal void WhenDeferredSettled(
            Action<NeoScriptExecutionResult> complete,
            Action<Exception> fail)
        {
            var failureRecovery = this.failureRecovery;
            var failureObserver = this.failureObserver;
            var abandonmentObserver = this.abandonmentObserver;
            var resume = this.resume;
            var suspension = this.suspension;

            if (suspension == null || resume == null)
            {
                throw new InvalidOperationException(
                    "Cannot attach deferred handlers to a completed action result.");
            }
            NeoClient client = suspension.Client;
            void FailObserved(Exception exception)
            {
                if (failureRecovery is not null)
                {
                    NeoScriptExecutionResult? recovered;
                    try
                    {
                        // The catch frames' mutations batch as the frames
                        // that suspended them did.
                        client.EnterScriptWrites();
                        try
                        {
                            recovered = failureRecovery(exception);
                        }
                        finally
                        {
                            client.ExitScriptWrites();
                        }
                    }
                    catch (Exception recoveryException)
                    {
                        exception = recoveryException;
                        recovered = null;
                    }
                    if (recovered is not null)
                    {
                        try
                        {
                            complete(recovered.Value);
                        }
                        catch (Exception completionException)
                        {
                            fail(completionException);
                        }
                        return;
                    }
                }
                try
                {
                    failureObserver?.Invoke(exception);
                }
                catch (Exception observerException)
                {
                    fail(observerException);
                    return;
                }
                fail(exception);
            }

            suspension.SetContinuation(
                value =>
                {
                    NeoScriptExecutionResult resumed;
                    try
                    {
                        // The resumed frames' mutations batch as the frames
                        // that suspended them did.
                        client.EnterScriptWrites();
                        try
                        {
                            resumed = resume(value);
                        }
                        finally
                        {
                            client.ExitScriptWrites();
                        }
                    }
                    catch (Exception ex)
                    {
                        FailObserved(ex);
                        return;
                    }
                    try
                    {
                        complete(resumed);
                    }
                    catch (Exception ex)
                    {
                        // The NeoScript continuation already reached a result;
                        // do not run allocation failure observers a second time
                        // if the external completion callback itself fails.
                        fail(ex);
                    }
                },
                FailObserved);
            suspension.SetAbandonmentObserver(exception =>
            {
                try
                {
                    abandonmentObserver?.Invoke(exception);
                }
                catch (Exception observerException)
                {
                    fail(observerException);
                }
            });
        }

        /// <summary>Restore this invocation's authored stack only while its continuation runs.</summary>
        internal NeoScriptExecutionResult WithTrace(NeoScriptTraceState trace)
        {
            if (state is not PausedState paused || paused.resume is null)
                return this;
            var captured = trace.Capture();
            return new NeoScriptExecutionResult(new PausedState(
                paused.suspendedMemberId, paused.deferred, paused.suspension,
                value => trace.RestoreDuring(captured, () => paused.resume(value).WithTrace(trace)),
                error => trace.RestoreDuring(captured, () =>
                {
                    try
                    {
                        paused.failureObserver?.Invoke(error);
                        return true;
                    }
                    finally
                    {
                        trace.Attach(error);
                    }
                }),
                paused.abandonmentObserver,
                paused.failureRecovery is null ? null : error => trace.RestoreDuring(captured, () =>
                {
                    try
                    {
                        return paused.failureRecovery(error)?.WithTrace(trace);
                    }
                    finally
                    {
                        trace.Attach(error);
                    }
                })));
        }

        internal NeoScriptExecutionResult Then(
            Func<NeoScriptExecutionResult, NeoScriptExecutionResult> next)
        {
            // A failed recovery is already terminal. Advancing it could let a
            // later continuation replace the original failure with success.
            if (IsFailed)
                return this;
            if (!IsPaused)
                return next(this);
            return ThenPaused(next);
        }

        private NeoScriptExecutionResult ThenPaused(
            Func<NeoScriptExecutionResult, NeoScriptExecutionResult> next)
        {
            var resume = this.resume;
            var failureRecovery = this.failureRecovery;
            if (Deferred == null || suspension == null || resume == null)
            {
                throw new InvalidOperationException(
                    "Paused action result is missing deferred continuation state.");
            }
            return new NeoScriptExecutionResult(new PausedState(
                SuspendedMemberId
                    ?? throw new InvalidOperationException(
                        "Paused action result is missing its Function member id."),
                Deferred,
                suspension,
                value => next(resume(value)),
                failureObserver,
                abandonmentObserver,
                failureRecovery is null
                    ? null
                    : exception =>
                    {
                        NeoScriptExecutionResult? recovered =
                            failureRecovery(exception);
                        return recovered?.Then(next);
                    }));
        }

        internal NeoScriptExecutionResult ObserveFailure(
            Action<Exception> observer)
        {
            if (!IsPaused)
                return this;
            return ObservePausedFailure(observer);
        }

        private NeoScriptExecutionResult ObservePausedFailure(Action<Exception> observer)
        {
            var failureObserver = this.failureObserver;
            var abandonmentObserver = this.abandonmentObserver;
            if (Deferred == null || suspension == null || resume == null)
            {
                throw new InvalidOperationException(
                    "Paused action result is missing deferred continuation state.");
            }
            Action<Exception> combinedFailure = failureObserver is null
                ? observer
                : exception =>
                {
                    failureObserver(exception);
                    observer(exception);
                };
            Action<Exception> combinedAbandonment = abandonmentObserver is null
                ? observer
                : exception =>
                {
                    abandonmentObserver(exception);
                    observer(exception);
                };
            return new NeoScriptExecutionResult(new PausedState(
                SuspendedMemberId,
                Deferred,
                suspension,
                resume,
                combinedFailure,
                combinedAbandonment,
                failureRecovery));
        }

        internal NeoScriptExecutionResult RecoverFailure(
            Func<Exception, NeoScriptExecutionResult?> recovery)
        {
            if (!IsPaused)
                return this;
            return RecoverPausedFailure(recovery);
        }

        private NeoScriptExecutionResult RecoverPausedFailure(
            Func<Exception, NeoScriptExecutionResult?> recovery)
        {
            var failureRecovery = this.failureRecovery;
            var failureObserver = this.failureObserver;
            var resume = this.resume;
            if (Deferred == null || suspension == null || resume == null)
            {
                throw new InvalidOperationException(
                    "Paused action result is missing deferred continuation state.");
            }

            Func<Exception, NeoScriptExecutionResult?> combinedRecovery =
                exception =>
                {
                    if (failureRecovery is not null)
                    {
                        NeoScriptExecutionResult? recovered;
                        try
                        {
                            recovered = failureRecovery(exception);
                        }
                        catch (Exception recoveryException)
                        {
                            failureObserver?.Invoke(recoveryException);
                            return recovery(recoveryException)
                                ?? NeoScriptExecutionResult.Failed(
                                    recoveryException);
                        }
                        if (recovered is not null)
                        {
                            if (recovered.Value.IsFailed)
                            {
                                return recovery(recovered.Value.Failure!)
                                    ?? recovered;
                            }
                            return recovered.Value.IsPaused
                                ? recovered.Value.RecoverFailure(recovery)
                                : recovered;
                        }
                    }
                    failureObserver?.Invoke(exception);
                    return recovery(exception);
                };
            return new NeoScriptExecutionResult(new PausedState(
                SuspendedMemberId,
                Deferred,
                suspension,
                value => resume(value).RecoverFailure(recovery),
                null,
                abandonmentObserver,
                combinedRecovery));
        }
    }

    internal sealed class DeferredNativeFunctionSuspension
    {
        internal readonly NeoClient Client;
        private readonly object sync = new();
        private Action<object?>? completeContinuation;
        private Action<Exception>? failContinuation;
        private Action<Exception>? abandonmentObserver;
        private bool completed;
        private bool failed;
        private bool abandoned;
        private object? value;
        private Exception? exception;
        private Exception? abandonmentException;
        private bool invokerReturned;
        private bool completedInline;

        internal DeferredNativeFunctionSuspension(NeoClient client) => Client = client;

        internal void Complete(object? completedValue)
        {
            Action<object?>? continuation;
            lock (sync)
            {
                if (completed || failed || abandoned)
                {
                    throw new InvalidOperationException(
                        "Deferred Function completion was signaled more than once.");
                }
                completed = true;
                completedInline = !invokerReturned;
                value = completedValue;
                continuation = completeContinuation;
            }
            continuation?.Invoke(completedValue);
        }

        internal void Fail(Exception ex)
        {
            Action<Exception>? continuation;
            lock (sync)
            {
                if (completed || failed || abandoned)
                {
                    throw new InvalidOperationException(
                        "Deferred Function completion was signaled more than once.");
                }
                failed = true;
                completedInline = !invokerReturned;
                exception = ex;
                continuation = failContinuation;
            }
            continuation?.Invoke(ex);
        }

        internal void Cancel(string reason)
        {
            Fail(new OperationCanceledException(reason));
        }

        /// <summary>
        /// Releases execution-owned resources when an owning dialogue/client
        /// is disposed without turning that expected lifecycle event into a
        /// dialogue failure or resuming its NeoScript continuation.
        /// </summary>
        internal void Abandon(string reason)
        {
            Action<Exception>? observer;
            var cancellation = new OperationCanceledException(reason);
            lock (sync)
            {
                if (completed || failed || abandoned)
                    return;
                abandoned = true;
                abandonmentException = cancellation;
                observer = abandonmentObserver;
            }
            observer?.Invoke(cancellation);
        }

        internal void MarkInvokerReturned()
        {
            lock (sync)
            {
                invokerReturned = true;
            }
        }

        internal bool TryGetInlineResult(
            out object? completedValue,
            out Exception? completedError)
        {
            lock (sync)
            {
                if (!completedInline)
                {
                    completedValue = null;
                    completedError = null;
                    return false;
                }
                completedValue = value;
                completedError = exception;
                return true;
            }
        }

        internal void SetContinuation(
            Action<object?> complete,
            Action<Exception> fail)
        {
            bool callComplete;
            bool callFail;
            object? completedValue;
            Exception? completedError;
            lock (sync)
            {
                completeContinuation = complete;
                failContinuation = fail;
                callComplete = completed;
                callFail = failed;
                completedValue = value;
                completedError = exception;
            }
            if (callComplete)
            {
                complete(completedValue);
            }
            else if (callFail && completedError != null)
            {
                fail(completedError);
            }
        }

        internal void SetAbandonmentObserver(Action<Exception> observer)
        {
            bool callObserver;
            Exception? abandonedWith;
            lock (sync)
            {
                abandonmentObserver = observer;
                callObserver = abandoned;
                abandonedWith = abandonmentException;
            }
            if (callObserver && abandonedWith != null)
            {
                observer(abandonedWith);
            }
        }
    }
}
