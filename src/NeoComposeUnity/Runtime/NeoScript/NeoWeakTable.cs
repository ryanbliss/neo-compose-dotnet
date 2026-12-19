// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Runtime.CompilerServices;

namespace NeoCompose.Runtime.NeoScript
{
    internal static class NeoWeakTable
    {
        // Even remembering a miss strongly can keep a temporary collection
        // and its owner alive after the script returns.
        internal static TValue? Find<TKey, TValue>(this ConditionalWeakTable<TKey, TValue> table, TKey key)
            where TKey : class
            where TValue : class =>
            table.TryGetValue(key, out var value) ? value : null;
    }
}
