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
        /// Whether a collection that a construction's arguments name holds the
        /// row, as when a constructor keeps one entry of its list.
        /// </summary>
        internal bool IsConstructorArgumentEntry(ObjectMemberValue? construction, string id)
        {
            if (construction?.constructorArgs is not { Count: > 0 })
                return false;
            HashSet<string> parents = RentIdSet();
            try
            {
                CollectPlacementParents(id, parents);
                foreach (string parentId in parents)
                    if (parentId != construction.id
                        && TryGetValue(parentId, out MemberValue? parent)
                        && parent is not ObjectMemberValue { classId: not null }
                        && (IsConstructorArgument(construction, parentId) || IsConstructorArgumentEntry(construction, parentId)))
                        return true;
                return false;
            }
            finally
            {
                ReturnIdSet(parents);
            }
        }

        /// <summary>
        /// The rows a construction's arguments name, and every stored row those
        /// own. Collected when a replay first asks about a row it did not make.
        /// </summary>
        internal sealed class ConstructorArguments
        {
            private readonly NeoClient client;
            private readonly ObjectMemberValue root;
            private readonly ConstructorArguments? outer;
            private readonly HashSet<string>? replayed;
            private HashSet<string>? ids;

            private ConstructorArguments(NeoClient client, ObjectMemberValue root, ConstructorArguments? outer, HashSet<string>? replayed)
            {
                this.client = client;
                this.root = root;
                this.outer = outer;
                this.replayed = replayed;
            }

            /// <param name="outer">The replay around this one. It shares its rows when both name ids under one root.</param>
            /// <param name="replayed">The rows the replay publishes, which is empty when it begins.</param>
            internal static ConstructorArguments? Of(
                NeoClient client, ObjectMemberValue root, ConstructorArguments? outer = null, HashSet<string>? replayed = null) =>
                root.constructorArgs is { Count: > 0 }
                    ? new ConstructorArguments(client, root, ReferenceEquals(outer?.root, root) ? outer : null, replayed)
                    : null;

            private HashSet<string> Ids => ids ??= outer?.Ids ?? Collect();

            /// <summary>Whether the row is an argument's.</summary>
            internal bool Contains(string id) => !IsNew(id) && Ids.Contains(id);

            /// <summary>
            /// Whether an argument's stored row has the id a replay derives.
            /// Climbs from the row, since the rows an argument owns can be a
            /// whole scene.
            /// </summary>
            internal bool TakesDerivedId(string id)
            {
                if (!IsSaved(id) && !client.sessionData.values.ContainsKey(id))
                    return false;
                List<string> owners = client.RentIdList();
                HashSet<string> seen = client.RentIdSet();
                try
                {
                    owners.Add(id);
                    for (int i = 0; i < owners.Count; i++)
                    {
                        string owner = owners[i];
                        if (owner == root.id || !seen.Add(owner))
                            continue;
                        if (IsConstructorArgument(root, owner))
                            return true;
                        client.CollectPlacementParents(owner, owners);
                    }
                    return false;
                }
                finally
                {
                    client.ReturnIdSet(seen);
                    client.ReturnIdList(owners);
                }
            }

            // Most rows of a replay are its own. A body that writes to an
            // argument publishes the stored row again under its id.
            private bool IsNew(string id) =>
                replayed?.Contains(id) == true && client.candidateReplay is null && !IsSaved(id);

            private bool IsSaved(string id) =>
                client.data.values.ContainsKey(id) || client.saveData.values.ContainsKey(id)
                || client.userSource.userData.values.ContainsKey(id);

            /// <summary>
            /// Whether the row is an argument's, including one that only the
            /// argument's own expansion held until an edit stored it.
            /// </summary>
            internal bool ContainsPart(string id)
            {
                while (!Contains(id))
                {
                    if (Ids.Count == 0 || !client.TryFootprintRoot(id, out var root) || root == id)
                        return false;
                    id = root;
                }
                return true;
            }

            private HashSet<string> Collect()
            {
                // An argument can lead back to the construction, whose own rows don't count.
                var collected = new HashSet<string>(StringComparer.Ordinal) { root.id };
                CollectArguments(root, collected);
                collected.Remove(root.id);
                return collected;
            }

            private void CollectArguments(ObjectMemberValue construction, HashSet<string> collected)
            {
                foreach (var (id, type) in client.EnumerateTypedConstructorReferences(construction, NeoValueOwnership.Session))
                {
                    if (collected.Contains(id))
                        continue;
                    // A closed class's row types its own fields.
                    bool typed = client.ResolveValueRow(id) is ObjectMemberValue { valueType: null, classId: { } classId }
                        && !client.ResolveClassNode(classId).DeclaresParam;
                    Collect(id, typed ? null : client.ConstructorDependencyMember(id, type), collected);
                }
            }

            private void Collect(string id, Member? member, HashSet<string> collected)
            {
                if (!collected.Add(id) || client.ResolveValueRow(id) is not { } row)
                    return;
                foreach (var (childId, child) in new OwnedChildLinks(client, row, member, storedOnly: true))
                    Collect(childId, child, collected);
                if (row is ObjectMemberValue construction && NamesAnotherRow(construction, collected))
                    CollectArguments(construction, collected);
                if (member is ListMember list && client.IsUnorderedList(list) && client.TryResolveCollectionEntryMember(list, row) is { } entry)
                    foreach (string entryId in client.GetUnorderedListEntryIds(id))
                        Collect(entryId, entry, collected);
            }

            // A field that keeps an argument already led to its row.
            private bool NamesAnotherRow(ObjectMemberValue construction, HashSet<string> collected)
            {
                if (construction.constructorArgs is not { Count: > 0 } arguments)
                    return false;
                foreach (var token in arguments.Values)
                    if (ConstructorArgumentRowId(token) is { } id && !collected.Contains(id) && client.ResolveValueRow(id) is not null)
                        return true;
                return false;
            }
        }
    }
}
