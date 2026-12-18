// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    /// <summary>
    /// Factory input for a generated view which does not yet need a member
    /// node. The view either owns a temporary or reads a private Save row.
    /// </summary>
    public readonly struct NeoDetachedValue
    {
        internal readonly NeoScript.NeoScriptObject? Temporary;
        internal readonly ObjectMemberValue? Row;
        internal readonly ClassMember? Field;
        internal readonly NeoNodeKey Key;

        internal NeoDetachedValue(NeoScript.NeoScriptObject value) : this() => Temporary = value;

        internal NeoDetachedValue(ObjectMemberValue row, ClassMember? field, NeoNodeKey key) : this()
        {
            Row = row;
            Field = field;
            Key = key;
        }
    }
}
