// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    internal sealed class NeoClassHierarchy
    {
        private readonly ProjectData data;
        private readonly Dictionary<string, List<string>> children = new(StringComparer.Ordinal);
        private readonly Dictionary<string, IReadOnlyList<string>> families = new(StringComparer.Ordinal);

        internal NeoClassHierarchy(ProjectData data)
        {
            this.data = data ?? throw new ArgumentNullException(nameof(data));
            // NeoClient validates the export after constructing the graph. Leave
            // malformed collections and records to its schema diagnostics.
            if (data.classes != null)
                foreach (var schema in data.classes.Values)
                {
                    if (schema?.extendsClassId is not string parent)
                        continue;
                    if (!children.TryGetValue(parent, out var descendants))
                        children[parent] = descendants = new List<string>();
                    descendants.Add(schema.id);
                }
        }

        // Both constructor analysis and relation expansion need the same
        // family. Only expand the requested subtree, once per schema.
        internal IReadOnlyList<string>? ClassAndSubclasses(string id)
        {
            if (!data.classes.ContainsKey(id))
                return null;
            lock (families)
            {
                if (families.TryGetValue(id, out var cached))
                    return cached;
                var family = new List<string> { id };
                for (int i = 0; i < family.Count; i++)
                {
                    if (!children.TryGetValue(family[i], out var next))
                        continue;
                    // Single inheritance means a reachable cycle must
                    // include the starting class.
                    foreach (string child in next)
                    {
                        if (child == id)
                            throw new InvalidOperationException($"Class inheritance contains a cycle at '{id}'.");
                        family.Add(child);
                    }
                }
                return families[id] = family;
            }
        }
    }
}
