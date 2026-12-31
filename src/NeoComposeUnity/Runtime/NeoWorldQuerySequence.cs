// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable

using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;

namespace NeoCompose.Runtime
{
    // The iterator retains row identities, never a getter frame or a rented
    // argument buffer. Each step unwraps against the consuming context.
    internal sealed class NeoWorldQuerySequence : NSGetterEvaluator.ScriptSequence
    {
        private readonly IEnumerable<string> source;
        private readonly string? gridId;

        internal NeoWorldQuerySequence(NeoClient client, TypeInfo element, string? gridId, IEnumerable<string> source)
            : base(client, element)
        {
            this.gridId = gridId;
            this.source = source;
        }

        protected override NSGetterEvaluator.ScriptCursor CreateCursor(NSGetterEvaluator.Context ctx) =>
            new Cursor(Owner, ElementType, gridId, source.GetEnumerator());

        internal static bool TryRead(NeoClient client, string id, TypeInfo element, NSGetterEvaluator.Context ctx, out object? value)
        {
            NeoValueNode? node = null;
            if (client.ReadValue(id, ref node) is not { IsRemoved: false } row)
            {
                value = null;
                return false;
            }
            string? filter = element is ClassTypeInfo type
                && type.classId is not ("system_f671535d-0eb6-4139-9caf-5c5276febd31" or "system_d7fa161b-b269-4bf1-9ec9-3aebec67e6e0" or "system_61b30a92-90dc-4bf8-8503-ee4f6414effc")
                ? type.classId : null;
            return TryUnwrap(row, node, filter, ctx, out value);
        }

        internal static bool TryUnwrap(MemberValue row, NeoValueNode? node, string? filter, NSGetterEvaluator.Context ctx, out object? value)
        {
            var client = ctx.client;
            // A stored placement names its concrete class. Replay and inferred classes
            // need the runtime reference to determine which class is visible.
            if (filter != null && node is { live: true } && !client.IsReplayingVirtualInstance
                && row is ObjectMemberValue { HasPayload: true, valueType: null, classId: { Length: > 0 } actual })
            {
                if (!client.ClassChainContains(actual, filter))
                {
                    // Changing this row's class can make it enter a watched result.
                    client.NoteRowRead(row, node);
                    value = null;
                    return false;
                }
                filter = null;
            }
            var ownership = client.TryGetValueOwnership(row.id, ref node, out var found) ? found : NeoValueOwnership.Asset;
            value = NSGetterEvaluator.UnwrapRow(row, ctx, ownership, node);
            if (filter != null && !NSGetterEvaluator.RuntimeClassExtends(value, filter, ctx))
            {
                value = null;
                return false;
            }
            return true;
        }

        private sealed class Cursor : NSGetterEvaluator.ScriptCursor
        {
            private IEnumerator<string>? source;
            private readonly string? gridId;

            internal Cursor(NeoClient client, TypeInfo element, string? gridId, IEnumerator<string> source)
                : base(client, element)
            {
                this.gridId = gridId;
                this.source = source;
            }

            protected override bool Advance(NSGetterEvaluator.Context ctx, out object? value)
            {
                if (gridId != null)
                    Owner.CommitScriptWritesForGrid(gridId);
                using var liveRows = Owner.ReadLiveRows();
                while (source!.MoveNext())
                {
                    string id = source.Current;
                    if (TryRead(Owner, id, ElementType, ctx, out value))
                        return true;
                }
                value = null;
                return false;
            }

            protected override void Release()
            {
                source?.Dispose();
                source = null;
            }
        }
    }
}
