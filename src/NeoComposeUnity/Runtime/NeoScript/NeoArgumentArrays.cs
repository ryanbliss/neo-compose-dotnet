// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;

namespace NeoCompose.Runtime.NeoScript
{
    /// <summary>
    /// One argument array per small arity. A caller rents one, hands it to a
    /// call that only reads it, and returns it; a nested call of the same
    /// arity finds it lent and allocates.
    /// </summary>
    internal static class NeoArgumentArrays
    {
        private const int MaxPooledArity = 4;

        // The arrays stay put and a flag tracks each loan, so renting and
        // returning store no reference (Mono write-barriers each one). A
        // plain flag, like the IR's other caches: evaluation is
        // single-threaded.
        private static readonly object?[][] buffers =
        {
            Array.Empty<object?>(),
            new object?[1],
            new object?[2],
            new object?[3],
            new object?[4],
        };
        private static readonly bool[] lent = new bool[MaxPooledArity + 1];

        internal static object?[] Rent(int arity)
        {
            if (arity > MaxPooledArity || lent[arity])
                return new object?[arity];
            lent[arity] = true;
            return buffers[arity];
        }

        internal static object?[] RentWith(object? arg0)
        {
            var args = Rent(1);
            args[0] = arg0;
            return args;
        }

        internal static object?[] RentWith(object? arg0, object? arg1)
        {
            var args = Rent(2);
            args[0] = arg0;
            args[1] = arg1;
            return args;
        }

        internal static object?[] RentWith(object? arg0, object? arg1, object? arg2)
        {
            var args = Rent(3);
            args[0] = arg0;
            args[1] = arg1;
            args[2] = arg2;
            return args;
        }

        internal static object?[] RentWith(object? arg0, object? arg1, object? arg2, object? arg3)
        {
            var args = Rent(4);
            args[0] = arg0;
            args[1] = arg1;
            args[2] = arg2;
            args[3] = arg3;
            return args;
        }

        internal static void Return(object?[] args)
        {
            int arity = args.Length;
            if (arity > MaxPooledArity || !ReferenceEquals(args, buffers[arity]))
                return;
            Clear(args);
            lent[arity] = false;
        }

        /// <summary>Drops the arguments a pooled array still holds.</summary>
        internal static void Clear(object?[] args)
        {
            // Mono write-barriers even a constant null array element store.
            // Array.Clear zeroes natively without barriers but pays an
            // icall, which measures cheaper only past two elements.
            if (args.Length > 2)
            {
                Array.Clear(args, 0, args.Length);
                return;
            }
            if (args.Length > 0)
                args[0] = null;
            if (args.Length > 1)
                args[1] = null;
        }
    }
}
