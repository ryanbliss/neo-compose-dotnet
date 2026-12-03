// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

namespace NeoCompose.Runtime.NeoScript
{
    /// <summary>List and Dictionary failures, with .NET's messages.</summary>
    internal static class NeoCollectionErrors
    {
        /// <summary>A List read, write or <c>RemoveAt</c> outside the list.</summary>
        internal static NeoRuntimeError ListIndexRange() => new(
            NeoErrorClass.NeoArgumentOutOfRangeError,
            "Index was out of range. Must be non-negative and less than the size of the collection. (Parameter 'index')");

        /// <summary>A <c>List.Insert</c> outside 0 through the list's count.</summary>
        internal static NeoRuntimeError ListInsertRange() => new(
            NeoErrorClass.NeoArgumentOutOfRangeError,
            "Index must be within the bounds of the List. (Parameter 'index')");

        /// <summary>A Dictionary read of a missing key; <c>key</c> is the key's <c>ToString()</c>.</summary>
        internal static NSGetterRuntimeError KeyNotFound(string key) => new(
            $"The given key '{key}' was not present in the dictionary.",
            NeoErrorContract.NeoKeyNotFoundError);
    }
}
