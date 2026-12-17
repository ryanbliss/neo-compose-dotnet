// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Reflection;

namespace NeoCompose.Runtime
{
    /// <summary>CLR display names for diagnostics. Keep type-name access in one place.</summary>
    internal static class NeoDiagnostic
    {
        internal static string NameOf(object? value) => value is null ? "null" : NameOf(value.GetType());

        internal static string NameOf(MemberInfo member) => member.Name;

        internal static string FullNameOf(object? value) => value is null ? "null" : FullNameOf(value.GetType());

        internal static string FullNameOf(System.Type type) => type.FullName ?? NameOf(type);
    }
}
