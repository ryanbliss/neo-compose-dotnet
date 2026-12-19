// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace NeoCompose.Runtime
{
    /// <summary>Stored offsets of a generated NeoCellPattern, in pattern order.</summary>
    public interface INeoCellPattern : IReadOnlyList<Vector2Int>
    {
    }

    /// <summary>
    /// Base of the generated system class <c>NeoCellPattern</c>, so a pattern
    /// reads as its offsets without walking rows per access.
    /// </summary>
    public abstract class NeoGeneratedCellPatternValue : NeoGeneratedClassValue, INeoCellPattern
    {
        // The pattern row's node, kept so a repeated read looks its id up once.
        private NeoValueNode? rowNode;

        protected NeoGeneratedCellPatternValue(
            NeoClient client,
            NeoMemberClass node,
            string fallbackClassId,
            bool isReadOnly = true,
            NeoValueOwnership inheritedStorageOwnership = NeoValueOwnership.Asset)
            : base(client, node, fallbackClassId, isReadOnly, inheritedStorageOwnership)
        {
        }

        protected NeoGeneratedCellPatternValue(NeoClient client, NeoDetachedValue value, bool isReadOnly)
            : base(client, value, isReadOnly)
        {
        }

        internal NeoCellPatternOffsets OffsetSnapshot => NeoCellPatternOffsets.Snapshot(this, ref rowNode);
        internal Vector2Int[] Offsets => OffsetSnapshot.Values;

        protected bool PatternContains(Vector2Int offset) => OffsetSnapshot.Contains(offset);

        protected IReadOnlyList<Vector2Int> PatternCells(Vector2Int origin)
        {
            var offsets = Offsets;
            var cells = new Vector2Int[offsets.Length];
            for (int i = 0; i < offsets.Length; i++)
                cells[i] = NeoCellPatternRuntime.Translated(offsets[i], origin);
            return cells;
        }

        protected object? PatternWithCenter() => NeoCellPatternRuntime.WithCenter(this, Offsets, Client.CreateGetterContext(NeoValueOwnership.Session));
        protected object? PatternWithoutCenter() => NeoCellPatternRuntime.WithoutCenter(this, Offsets, Client.CreateGetterContext(NeoValueOwnership.Session));
        protected object? PatternTranslate(Vector2Int offset) => NeoCellPatternRuntime.Translate(this, Offsets, Client.CreateGetterContext(NeoValueOwnership.Session), offset);
        protected object? PatternUnion(INeoCellPattern other) => NeoCellPatternRuntime.Union(Offsets, Client.CreateGetterContext(NeoValueOwnership.Session), other);

        // Explicit, so the generated NeoScript Count keeps its ordinary meaning.
        int IReadOnlyCollection<Vector2Int>.Count => Offsets.Length;

        Vector2Int IReadOnlyList<Vector2Int>.this[int index] => Offsets[index];

        public OffsetEnumerator GetEnumerator() => new(Offsets);

        IEnumerator<Vector2Int> IEnumerable<Vector2Int>.GetEnumerator() => GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        /// <summary>Enumerates the offsets read when enumeration began.</summary>
        public struct OffsetEnumerator : IEnumerator<Vector2Int>
        {
            private readonly Vector2Int[] offsets;
            private int index;

            internal OffsetEnumerator(Vector2Int[] offsets)
            {
                this.offsets = offsets;
                index = -1;
            }

            public readonly Vector2Int Current => offsets[index];

            readonly object IEnumerator.Current => Current;

            public bool MoveNext() => ++index < offsets.Length;

            public void Reset() => index = -1;

            public readonly void Dispose()
            {
            }
        }
    }
}
