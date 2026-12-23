using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
        /// <summary>Whether a construction's own arguments name the row.</summary>
        internal static bool IsConstructorArgument(ObjectMemberValue? construction, string? id)
        {
            if (id is null || construction?.constructorArgs is not { Count: > 0 } arguments)
                return false;
            foreach (var token in arguments.Values)
                if (ConstructorArgumentRowId(token) == id)
                    return true;
            return false;
        }

        /// <summary>
        /// The rows a construction's arguments name, and every stored row those
        /// own. Collected when a replay first asks, since most never do.
        /// </summary>
        internal sealed class ConstructorArguments
        {
            private readonly NeoClient client;
            private readonly ObjectMemberValue root;
            private HashSet<string>? ids;

            private ConstructorArguments(NeoClient client, ObjectMemberValue root)
            {
                this.client = client;
                this.root = root;
            }

            internal static ConstructorArguments? Of(NeoClient client, ObjectMemberValue root) =>
                root.constructorArgs is { Count: > 0 } ? new ConstructorArguments(client, root) : null;

            internal bool Contains(string id) => (ids ??= Collect()).Contains(id);

            /// <summary>
            /// Whether the row is an argument's, including one that only the
            /// argument's own expansion held until an edit stored it.
            /// </summary>
            internal bool ContainsPart(string id)
            {
                while (!Contains(id))
                {
                    if (ids!.Count == 0 || !client.TryFootprintRoot(id, out var root) || root == id)
                        return false;
                    id = root;
                }
                return true;
            }

            private HashSet<string> Collect()
            {
                var collected = new HashSet<string>(StringComparer.Ordinal);
                var pending = new Stack<(string id, Member? member)>();
                foreach (var (id, type) in client.EnumerateTypedConstructorReferences(root, NeoValueOwnership.Session))
                    pending.Push((id, client.ConstructorDependencyMember(id, type)));
                while (pending.Count > 0)
                {
                    var (id, member) = pending.Pop();
                    if (!collected.Add(id) || client.ResolveValueRow(id) is not { } row)
                        continue;
                    foreach (var child in new OwnedChildLinks(client, row, member, storedOnly: true))
                        pending.Push(child);
                    if (member is ListMember list && client.IsUnorderedList(list) && client.TryResolveCollectionEntryMember(list, row) is { } entry)
                        foreach (string entryId in client.GetUnorderedListEntryIds(id))
                            pending.Push((entryId, entry));
                }
                return collected;
            }
        }
    }
}
