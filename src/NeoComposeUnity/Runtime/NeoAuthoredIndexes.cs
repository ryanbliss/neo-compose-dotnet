// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable

using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    /// <summary>
    /// Indexes derived only from a <see cref="ProjectData"/>'s authored rows
    /// (P104 §4.2). Every client of that instance shares one, so a user
    /// client and the save clients after it build them once. Partition
    /// loads and unloads update them in place, as they update the shared rows.
    /// </summary>
    internal sealed class NeoAuthoredIndexes
    {
        internal readonly Dictionary<string, HashSet<string>> entriesByContainer = new();
        internal readonly Dictionary<string, string> containerByRow = new();
        internal readonly Dictionary<string, MemberValue> listenerRoots = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, NeoValueOwnership> ownership = new();
        internal readonly Dictionary<string, NeoValueOwnership> storageRoots = new();

        /// <summary>
        /// The slot of each Save or User authored row, which a save row at
        /// that id overlays. P127 §15's save pass reads it to type the rows
        /// a save holds without walking the authored graph.
        /// </summary>
        internal readonly Dictionary<string, Member> storedSlots = new(StringComparer.Ordinal);

        // A grid's Children slot can name a row in an unopened partition.
        // Preserve the original traversal order and the generic slot context.
        internal List<(string id, Member? member, NeoValueOwnership inherited,
            MemberValue? parent, Member? parentMember)> missingSlots = new();

        // Unloading frees dictionary slots that later loads reuse before
        // appending. Parent inference preserves dictionary enumeration order.
        internal int removedRows;
        internal NeoClassHierarchy? hierarchy;

        // Built and dropped under a lock on this instance, because clients of
        // one project can run on different threads. Neither changes once
        // built, so readers hold no lock. A client that edits the schema in
        // place drops both.
        internal Dictionary<NeoValueOwnership, List<Member>>? staticMembers;
        internal NeoGeneratedTypesSupport.ConstructorInitializerIndex? initializers;

        /// <summary><see cref="ProjectData.valuesEpoch"/> when <see cref="initializers"/> read the default rows.</summary>
        internal int initializersEpoch;
        internal bool membershipBuilt;
        internal bool ownershipBuilt;
        internal int ownershipEpoch;
    }
}
