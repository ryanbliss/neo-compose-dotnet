// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

namespace NeoCompose.Runtime.NeoScript
{
    /// <summary>
    /// Error thrown by the NeoScript runtime evaluator. Mirrors the
    /// TS-side <c>NSGetterRuntimeError</c>.
    ///
    /// <para>Surfaces when:
    /// <list type="bullet">
    ///   <item><description>a referenced schema key has no entry at runtime</description></item>
    ///   <item><description>an <see cref="Json.ReferencePointer"/>'s
    ///   <c>valueId</c> dereferences a missing
    ///   <see cref="Json.MemberValue"/> row</description></item>
    ///   <item><description>a <c>throw</c> instruction is reached</description></item>
    ///   <item><description>arithmetic / comparison sees a non-numeric operand</description></item>
    ///   <item><description>a force-unwrap (<c>!</c>) hits null</description></item>
    /// </list></para>
    ///
    /// <para>Caught by <see cref="NeoMemberNSProperty.Compute"/> and
    /// surfaced as the <see cref="NSGetterResult.error"/> string. Other
    /// unexpected runtime errors propagate as the generic
    /// <see cref="System.Exception"/> they're thrown as.</para>
    /// </summary>
    public class NSGetterRuntimeError : System.Exception
    {
        public System.Collections.Generic.IReadOnlyList<NeoScriptStackFrame>? NeoScriptFrames => Data["neoScriptFrames"] as System.Collections.Generic.IReadOnlyList<NeoScriptStackFrame>;
        /// <summary>The failure and its captured NeoScript call sites, including source locations when available.</summary>
        public override string Message => NeoScriptDebug.FormatMessage(DiagnosticMessage, NeoScriptFrames);

        // Wrappers keep diagnostic context separate from the original error text.
        // Authored NeoError.Message continues to come from Payload.Message.
        internal string DiagnosticMessage => base.Message;

        internal NeoScriptErrorPayload Payload
        {
            get;
        }

        /// <summary>
        /// A text read named the variable that failed. Texts that read that
        /// text pass the error on as it is. The wrappers a failure passes on
        /// its way out of a read copy the mark: an evaluator frame, a native
        /// reentry, a sort comparison, an action listener and a host error
        /// that holds the failure, such as a sparse replay's. A static
        /// construction's failure does not, because the client keeps it and
        /// throws it again, and neither does the error this one wraps.
        /// </summary>
        internal bool NamedByText;

        public NSGetterRuntimeError(string message) : this(message, NeoErrorContract.NeoInvalidOperationError) { }

        internal NSGetterRuntimeError(string message, string errorClassId) : base(message)
        {
            Payload = new NeoScriptErrorPayload(errorClassId, message);
        }

        internal NSGetterRuntimeError(string message, string errorClassId, System.Exception cause) : base(message, cause)
        {
            Payload = new NeoScriptErrorPayload(errorClassId, message);
        }

        public NSGetterRuntimeError(string message, System.Exception innerException) : base(message, innerException)
        {
            if (innerException is NSGetterRuntimeError runtime)
            {
                Payload = runtime.Payload;
                NamedByText = runtime.NamedByText;
            }
            else
            {
                Payload = new NeoScriptErrorPayload(NeoErrorContract.NeoInvalidOperationError, message);
                // A replay reports a script failure as a host error that holds it.
                System.Exception? cause = innerException.InnerException;
                while (cause is not null and not NSGetterRuntimeError)
                    cause = cause.InnerException;
                NamedByText = cause is NSGetterRuntimeError { NamedByText: true };
            }
            if (innerException.Data.Contains("neoScriptFrames"))
                Data["neoScriptFrames"] = innerException.Data["neoScriptFrames"];
        }
    }

    internal sealed class NeoAmbiguousImplementationError : NSGetterRuntimeError
    {
        internal NeoAmbiguousImplementationError(string message) : base(message) { }
    }

    internal sealed class NeoMissingInterfaceImplementationError : NSGetterRuntimeError
    {
        internal NeoMissingInterfaceImplementationError(string message) : base(message) { }
    }

    /// <summary>
    /// A persisted-body validation failure raised before that body's first
    /// instruction executes. Authored try/catch blocks must not intercept
    /// these compiler/runtime compatibility failures.
    /// </summary>
    internal sealed class NeoScriptPreExecutionValidationError
        : NSGetterRuntimeError
    {
        internal NeoScriptPreExecutionValidationError(string message)
            : base(message) { }
    }

    /// <summary>
    /// Infrastructure failure used when generated native Function delegates
    /// are unavailable. It preserves the existing public runtime-error shape
    /// while remaining outside authored NeoScript catch clauses.
    /// </summary>
    internal sealed class NativeFunctionDelegateUnavailableError
        : NSGetterRuntimeError
    {
        internal NativeFunctionDelegateUnavailableError(string message)
            : base(message) { }
    }

    /// <summary>A host integrity guard that authored catches and sort wrappers must preserve.</summary>
    internal sealed class NeoSortIntegrityError : NSGetterRuntimeError
    {
        internal NeoSortIntegrityError(string message) : base(message) { }
    }

    /// <summary>
    /// The one place that says which runtime errors are ordinary authored
    /// failures and which are control faults. Mirrors the TS
    /// <c>isCatchableNeoScriptRuntimeError</c> predicate: a control fault
    /// must neither be intercepted by an authored <c>catch</c> nor be
    /// re-wrapped into a plain <see cref="NSGetterRuntimeError"/> by a
    /// framing helper, because both erase the class its host handling keys
    /// on.
    /// </summary>
    internal static class NeoScriptErrorClassification
    {
        internal static bool IsLoggedHostFailure(System.Exception exception) =>
            exception is NSGetterRuntimeError error && error.Payload.ClassId == NeoErrorContract.NeoHostError;

        /// <summary>
        /// True when an authored <c>try/catch</c> may intercept the error.
        /// </summary>
        internal static bool IsAuthoredCatchable(System.Exception exception) =>
            exception is NSGetterRuntimeError
            && exception is not NeoScriptPreExecutionValidationError
            && exception is not NativeFunctionDelegateUnavailableError
            && exception is not NeoScriptControlError
            && exception is not NeoSortIntegrityError;

        /// <summary>
        /// True when a framing helper may replace the error with a renamed
        /// <see cref="NSGetterRuntimeError"/>. Strictly narrower than
        /// <see cref="IsAuthoredCatchable"/>: a deferred-Function fault stays
        /// authored-catchable but keeps its class, because
        /// <c>functionErrorCheck</c> and the deferred machinery dispatch on
        /// the type rather than the message.
        /// </summary>
        internal static bool IsRewrappable(System.Exception exception) =>
            IsAuthoredCatchable(exception)
            && exception is not NeoDeferredFunctionRuntimeError;
    }
}
