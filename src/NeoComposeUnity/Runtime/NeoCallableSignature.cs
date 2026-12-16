// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System.Collections.Generic;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    /// <summary>Callable identity for stored overload validation and closed interface mapping.</summary>
    internal static class NeoCallableSignature
    {
        internal static string Name(string key)
        {
            int separator = key.IndexOf('#');
            return separator < 0 ? key : key.Substring(0, separator);
        }

        // Open T and T? share their parameter identity for an unconstrained T.
        internal static TypeBinding TypeIdentity(TypeInfo type) => type is VoidTypeInfo
            ? TypeBinding.Closed(new TypeHead(MemberKind.Void, true))
            // A plain Set is spelled as a Lookup; it binds as the Set it declares.
            : Erase(NeoTypeBindings.SignatureOf(NeoTypeRules.Declared(type)));

        private static TypeBinding Erase(TypeBinding binding)
        {
            if (binding.Kind != TypeBindingKind.Closed)
                return binding;
            var head = binding.Head!.WithoutNames();
            if (!TypeBindings.IsValueType(head))
                head = head.WithRequired(true);
            return TypeBinding.Closed(head, TypeBindings.Map(binding.BindingMap, Erase));
        }

        internal static string ParametersKey(int arity, IEnumerable<FunctionArgumentTypeInfo> parameters)
        {
            var key = new System.Text.StringBuilder().Append(arity).Append(':');
            bool first = true;
            foreach (var parameter in parameters)
            {
                if (!first)
                    key.Append(';');
                key.Append(parameter.mode?.ToString() ?? "value").Append(':').Append(NeoTypeSources.Key(TypeIdentity(parameter)));
                first = false;
            }
            return key.ToString();
        }
    }
}
