// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json.Linq;

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
        // Constructor arguments are replay references, not owned fields. Keep
        // their inputs across storage transitions (including detached Session
        // clones), without assigning parents or changing reference identities.
        private void RetainConstructorDependencies(MemberValue value)
        {
            var plan = new NeoWritePlan(this);
            StageConstructorDependencies(plan, value);
            if (plan.Rows.Count > 0)
                plan.Commit();
        }

        private void StageConstructorDependencies(NeoWritePlan plan, MemberValue value, NeoValueOwnership? target = null)
        {
            if (value is not ObjectMemberValue { constructorArgs: { Count: > 0 } })
                return;
            NeoValueOwnership targetOwnership = target ?? PersistedOwnership;
            var sourceOwnership = targetOwnership == PersistedOwnership ? NeoValueOwnership.Session : PersistedOwnership;
            Queue<(string id, Member? member, TypeInfo? argument)>? pending = null;
            foreach (var link in EnumerateTypedConstructorReferences(value, targetOwnership, plan))
                (pending ??= new()).Enqueue((link.id, null, link.type));
            if (pending is null)
                return;

            var visited = new HashSet<string>();
            var copies = new List<MemberValue>();
            while (pending.Count > 0)
            {
                var (id, member, argument) = pending.Dequeue();
                if (!visited.Add(id))
                    continue;
                MemberValue? row;
                if (!plan.TryGetWritable(targetOwnership, id, out row))
                {
                    // Existing authored identities must keep resolving through
                    // the export, even if Session has an override at that id.
                    if (data.values.ContainsKey(id)
                        || !plan.TryGetWritable(sourceOwnership, id, out row))
                        continue;
                    // A saved field still holds this input. A Session copy
                    // would hide it, so the recipe reads it in place.
                    if (argument is not null && targetOwnership == NeoValueOwnership.Session && HeldByStoredField(row, visited))
                    {
                        visited.Remove(id);
                        continue;
                    }
                    copies.Add(CloneValueRow(row));
                }
                // Inferring a constructor input's member can walk all of its parents.
                // Only a writable row that we actually traverse needs that context.
                if (argument is not null)
                    member = ConstructorDependencyMember(id, argument);
                foreach (var child in EnumerateOwnedChildLinks(row, member))
                    if (ChildOwnership(child.member, targetOwnership) != sourceOwnership)
                        pending.Enqueue((child.valueId, child.member, null));
                if (member is ListMember list && IsUnorderedList(list))
                {
                    var owner = GetWritableStore(targetOwnership).values.ContainsKey(id) ? targetOwnership : sourceOwnership;
                    var entry = TryResolveCollectionEntryMember(list, row);
                    foreach (var childId in EnumerateContainerMemberValueIds(owner, id))
                        pending.Enqueue((childId, entry, null));
                }
                foreach (var link in EnumerateTypedConstructorReferences(row, targetOwnership, plan))
                    pending.Enqueue((link.id, null, link.type));
            }

            foreach (var row in copies)
                plan.Set(targetOwnership, row, silent: true);
        }

        /// <summary>Whether a saved row outside <paramref name="copied"/> owns <paramref name="row"/>.</summary>
        private bool HeldByStoredField(MemberValue row, HashSet<string> copied)
        {
            if (row.containerId is not null || TryResolveVirtualPlacement(row.id, out _))
                return true;
            object? parents = IndexedPlacementParents(PersistedOwnership, row.id);
            if (parents is string single)
                return Holds(single);
            if (parents is HashSet<string> several)
                foreach (string parent in several)
                    if (Holds(parent))
                        return true;
            return false;

            // The index also lists the recipes that name the row as an argument.
            bool Holds(string parentId) =>
                !copied.Contains(parentId)
                && PersistedData.values.TryGetValue(parentId, out MemberValue? parent)
                && (parent is not ObjectMemberValue recipe || recipe.value?.ContainsValue(row.id) == true);
        }

        // Most captures contain only attached recipes. Check their indexed
        // placements before paying for a full durable reachability walk. This
        // gate never decides which rows to remove; ambiguous cases take that walk.
        private bool HasUnplacedPersistedRecipe()
        {
            string? rootId = data.members[RootMemberId(PersistedOwnership)].valueId;
            var staticRoots = RentIdSet();
            var parents = RentIdSet();
            try
            {
                foreach (var member in ValueInferenceIndex.StaticMembers(this, PersistedOwnership))
                    if (TryResolveStaticBinding(member, PersistedOwnership, out string? id))
                        staticRoots.Add(id);
                foreach (var row in PersistedData.values.Values)
                {
                    if (row is not ObjectMemberValue recipe || !IsVirtualInstanceRoot(recipe)
                        || row.IsRemoved || row.id == rootId || staticRoots.Contains(row.id)
                        || authoredStorageRoots.TryGetValue(row.id, out var scope) && scope == PersistedOwnership
                        || IsVirtualStorageBoundary(row.id, PersistedOwnership, out _)
                        || row.mapKey is { Length: > 0 } map && !loadedPartitionRowIds.ContainsKey(map))
                        continue;
                    parents.Clear();
                    CollectPlacementParents(row.id, parents);
                    if (row.containerId is not null)
                        parents.Add(row.containerId);
                    bool placed = false;
                    foreach (string parentId in parents)
                    {
                        if (!TryGetOverlaidValue(PersistedOwnership, parentId, out MemberValue? parent) || parent.IsRemoved)
                            continue;
                        if (row.containerId == parentId && parent is ArrayMemberValue { value: not null })
                        {
                            placed = true;
                            break;
                        }
                        TryInferMemberForValueId(parentId, out var member);
                        if (member is ListMember or DictionaryMember)
                        {
                            if (IndexedCollectionChild(member, parent, row.id) is Member entry
                                && ChildOwnership(entry, PersistedOwnership) == PersistedOwnership
                                && HasCollectionEntryLink(PersistedOwnership, parentId, row.id, parent))
                            {
                                placed = true;
                                break;
                            }
                            continue;
                        }
                        if (parent is ObjectMemberValue obj)
                        {
                            placed = ConstructorArgsReference(obj, row.id);
                            if (!placed)
                                foreach (var child in EnumerateOwnedChildLinks(obj, member))
                                    if (child.valueId == row.id && ChildOwnership(child.member, PersistedOwnership) == PersistedOwnership)
                                    {
                                        placed = true;
                                        break;
                                    }
                        }
                        if (!placed)
                            foreach (var child in EnumerateVirtualReachableChildLinks(PersistedOwnership, parentId))
                                if (child.valueId == row.id && ChildOwnership(child.member, PersistedOwnership) == PersistedOwnership)
                                {
                                    placed = true;
                                    break;
                                }
                        if (placed)
                            break;
                    }
                    if (!placed)
                        return true;
                }
                return false;
            }
            finally
            {
                ReturnIdSet(staticRoots);
                ReturnIdSet(parents);
            }
        }

        private static readonly NeoValueOwnership[] WritableStores =
        {
            NeoValueOwnership.Session,
            NeoValueOwnership.Save,
            NeoValueOwnership.User,
        };

        private bool HasStoredSource(string id, HashSet<string> removing)
        {
            // During reclamation, a staged edit can only cut existing edges.
            // A virtual field's parent counts here only if it has a stored row.
            static bool Outside(object? parents, HashSet<string> visited) =>
                parents != null && (parents is not string p || !visited.Contains(p));
            if (Outside(IndexedPlacementParents(NeoValueOwnership.Save, id), removing) ||
                Outside(IndexedPlacementParents(NeoValueOwnership.Session, id), removing) ||
                Outside(IndexedPlacementParents(NeoValueOwnership.User, id), removing) ||
                ValueInferenceIndex.Parents.ContainsKey(id))
                return true;
            rowIndex.TryGetValue(id, out var slot);
            if (slot.node is { } node)
            {
                if (node.save?.containerId != null || node.session?.containerId != null || node.user?.containerId != null)
                    return true;
            }
            else
                foreach (var store in WritableStores)
                    if (GetWritableStore(store).values.TryGetValue(id, out var row) && row.containerId != null)
                        return true;
            if (!slot.TryPlacement(out var field) || removing.Contains(field.parentValueId))
                return false;
            string owner = field.parentValueId;
            if (ExistingValueNode(owner) is { } parent)
                return parent.save != null || parent.session != null || parent.user != null;
            return saveData.values.ContainsKey(owner) || sessionData.values.ContainsKey(owner) || userSource.userData.values.ContainsKey(owner);
        }

        /// <summary>
        /// Whether a recipe outside <paramref name="removing"/>, in any
        /// writable store, needs the <paramref name="ownership"/> row
        /// <paramref name="valueId"/> as a constructor argument, directly or
        /// as something an argument owns. A loaded root's footprint holds
        /// what an adopted argument owns, and removes those rows one by one.
        /// </summary>
        private bool IsLiveConstructorInput(
            NeoWritePlan plan, NeoValueOwnership ownership, string valueId, HashSet<string> removing)
        {
            if (plan.ReclaimingEntries && !HasStoredSource(valueId, removing))
                return false;
            HashSet<string> seen = RentIdSet();
            try
            {
                return Named(valueId);
            }
            finally
            {
                ReturnIdSet(seen);
            }

            bool Named(string id)
            {
                HashSet<string> parents = RentIdSet();
                try
                {
                    CollectPlacementParents(id, parents);
                    plan.CollectParentCandidates(id, parents);
                    foreach (NeoValueOwnership store in WritableStores)
                        if (plan.TryGetWritable(store, id, out MemberValue? row) && row!.containerId is string container)
                            parents.Add(container);
                    foreach (string parentId in parents)
                    {
                        // An object can name one child as an argument and hold
                        // another in a field, so a seen parent is read again.
                        if (removing.Contains(parentId))
                            continue;
                        bool stored = false;
                        foreach (NeoValueOwnership store in WritableStores)
                        {
                            if (!plan.TryGetWritable(store, parentId, out MemberValue? parent) || parent!.IsRemoved)
                                continue;
                            if (parent is ObjectMemberValue { classId: null, value: { } pairs }
                                && pairs.ContainsKey(id) && !pairs.ContainsValue(id)
                                && PlannedMember(plan, parentId) is DictionaryMember { KeyKind: not NeoDictionaryKeyKind.Value })
                                continue;
                            stored = true;
                            // A recipe reads its own store's copy first.
                            if (parent is ObjectMemberValue { classId: not null } recipe
                                && (store == ownership || !plan.TryGetWritable(store, id, out _))
                                && ConstructorArgsReference(recipe, id))
                                return true;
                        }
                        // What an input owns is an input too: a collection
                        // argument's entries, and a Class argument's fields.
                        if (stored && seen.Add(parentId) && Named(parentId))
                            return true;
                    }
                    return false;
                }
                finally
                {
                    ReturnIdSet(parents);
                }
            }
        }

        /// <summary>Whether an authored construction needs the authored row <paramref name="valueId"/> as an argument or an entry of one.</summary>
        private bool IsAuthoredArgument(string valueId)
        {
            if (!ValueInferenceIndex.Parents.TryGetValue(valueId, out var parents))
                return false;
            foreach (var parent in parents)
                if (parent.Value is ObjectMemberValue { classId: not null } recipe
                    ? ConstructorArgsReference(recipe, valueId)
                    : IsAuthoredArgument(parent.Key))
                    return true;
            return false;
        }

        /// <summary>
        /// Marks the rows of <paramref name="ownership"/> that recipes stored
        /// in the other writable stores name, such as a Save row a Session
        /// stack was built from before either was saved. A recipe reads its
        /// own store's copy first, so that copy releases the row.
        /// </summary>
        private void MarkOtherStoreConstructorInputs(NeoValueOwnership ownership, HashSet<string> reachable)
        {
            var target = GetWritableStore(ownership).values;
            foreach (NeoValueOwnership store in WritableStores)
            {
                if (store == ownership)
                    continue;
                foreach (MemberValue row in GetWritableStore(store).values.Values)
                {
                    if (row is not ObjectMemberValue { constructorArgs: { Count: > 0 } } recipe
                        || recipe.IsRemoved
                        || !NamesRowIn(recipe, target))
                        continue;
                    foreach (var dependency in EnumerateConstructorDependencyLinks(recipe, ownership))
                        if (!GetWritableStore(store).values.ContainsKey(dependency.id))
                            MarkReachableValue(ownership, dependency.id, reachable, dependency.member);
                }
            }
        }

        internal static string? ConstructorArgumentRowId(JToken? token)
        {
            if (token?.Type == JTokenType.String)
                return token.Value<string>();
            if (token is JObject selection && selection.Count == 3
                && selection["classId"]?.Type == JTokenType.String
                && selection["variantId"]?.Type == JTokenType.String
                && selection["rowValueId"]?.Type == JTokenType.String)
                return selection["rowValueId"]!.Value<string>();
            return null;
        }

        private static bool NamesRowIn(ObjectMemberValue recipe, Dictionary<string, MemberValue> values)
        {
            foreach (JToken? token in recipe.constructorArgs!.Values)
                if (ConstructorArgumentRowId(token) is string id && values.ContainsKey(id))
                    return true;
            return false;
        }

        /// <summary>
        /// Whether a recipe stored outside <paramref name="ownership"/> names
        /// <paramref name="valueId"/>, which keeps it reachable there.
        /// </summary>
        private bool OtherStoreRecipeNames(NeoValueOwnership ownership, string parentId, string valueId)
        {
            foreach (NeoValueOwnership store in WritableStores)
                if (store != ownership
                    && TryGetWritableValue(store, parentId, out MemberValue? parent)
                    && parent is ObjectMemberValue { classId: not null } recipe
                    && !recipe.IsRemoved
                    && ConstructorArgsReference(recipe, valueId)
                    && !GetWritableStore(store).values.ContainsKey(valueId))
                    return true;
            return false;
        }

        private IEnumerable<(string id, Member? member)> EnumerateConstructorDependencyLinks(
            MemberValue value, NeoValueOwnership ownership)
        {
            foreach (var (id, type) in EnumerateTypedConstructorReferences(value, ownership))
                yield return (id, ConstructorDependencyMember(id, type));
        }

        private Member ConstructorDependencyMember(string id, TypeInfo type) =>
            TryInferMemberForValueId(id, out Member? member)
                ? member : NeoTypeBindingViews.View(NeoTypeBindings.ArgumentOf(NeoTypeRules.Declared(type)));

        private IEnumerable<(string id, TypeInfo type)> EnumerateTypedConstructorReferences(
            MemberValue value, NeoValueOwnership ownership, NeoWritePlan? plan = null, MemberInferenceWalk? ancestors = null)
        {
            if (value is not ObjectMemberValue { constructorArgs: { Count: > 0 } } row
                || row.instanceConstructorId is not string constructorId
                || !data.constructors.TryGetValue(constructorId, out var constructor)
                || constructor.argumentTypes.Length == 0)
                yield break;

            IReadOnlyDictionary<string, NeoGenericEnvEntry>? env = null;
            for (int index = 0; index < constructor.argumentTypes.Length; index++)
            {
                // Scalar arguments cannot retain another row. Some detached
                // authored frames have no closed placement until instantiated.
                if (!row.constructorArgs!.TryGetValue(ConstructorParameterId(constructor, index), out var token)
                    || ConstructorArgumentRowId(token) is not string argumentId)
                    continue;
                var written = constructor.argumentTypes[index];
                bool open = NeoTypeRules.ContainsParameter(written);
                if (!open && !NeoTypeSources.ConstructorArgumentStoresRow(written))
                    continue;
                // Only a runtime-constructed Class root carries a genericBindings
                // stamp, so a placed generic instance such as ValueWatcher<int>
                // closes its params through the PLACEMENT that declares it.
                // Without those arguments every generic constructor parameter
                // resolves unbound and the walk throws mid-commit.
                // As the server's constructor-argument ownership walk, with no
                // owner env.
                if (open)
                    env ??= row.typeSource is not null
                        ? NeoTypeSources.TypeSourcedClassRowEnv(this, row, constructor.classId)
                        : NeoGenericResolution.SlotRowEnv(this,
                            InferConstructedRow(row.id, ancestors) as ClassMember,
                            null, row.genericBindings, constructor.classId);
                var parameter = NeoNSFunctionRuntime.ResolveInvocationTypeInfo(this, written, env ?? NeoGenericResolution.EmptyEnv);
                if (token is JObject)
                {
                    if (parameter is not ClassTypeInfo variantType || !NeoReferenceTypes.IsVariantClass(this, variantType.classId))
                        continue;
                    var sourceOwnership = ownership == PersistedOwnership ? NeoValueOwnership.Session : PersistedOwnership;
                    MemberValue? boundRow;
                    bool found = plan is not null
                        ? plan.TryGet(ownership, argumentId, out boundRow) || plan.TryGet(sourceOwnership, argumentId, out boundRow)
                        : TryGetValue(ownership, argumentId, out boundRow) || TryGetValue(sourceOwnership, argumentId, out boundRow);
                    if (found && boundRow?.classId is string boundClassId)
                        yield return (argumentId, new ClassTypeInfo { type = MemberKind.Class, required = true, classId = boundClassId });
                    continue;
                }
                if (!NeoTypeSources.ConstructorArgumentStoresRow(parameter))
                    continue;
                var declared = NeoTypeRules.Declared(parameter);
                // Only collections and tuples can lead to further argument ids.
                if (declared.type is not (MemberKind.List or MemberKind.Set or MemberKind.Dictionary)
                    && TupleTypeInfo.From(declared) is null)
                {
                    yield return (argumentId, declared);
                    continue;
                }
                var pending = new Queue<(string id, TypeInfo type)>();
                var visited = new HashSet<string>();
                pending.Enqueue((argumentId, declared));
                while (pending.Count > 0)
                {
                    var (id, type) = pending.Dequeue();
                    if (!visited.Add(id))
                        continue;
                    yield return (id, type);
                    foreach (var entry in EnumerateArgumentEntries(id, type, ownership))
                        pending.Enqueue(entry);
                }
            }
        }

        /// <summary>The rows a collection or tuple argument holds.</summary>
        private IEnumerable<(string id, TypeInfo type)> EnumerateArgumentEntries(
            string id, TypeInfo type, NeoValueOwnership ownership)
        {
            TypeInfo? entryType = type switch
            {
                FunctionArgumentTypeInfo argument => argument.entryTypeInfo,
                CollectionTypeInfo collection => collection.entryTypeInfo,
                _ => null,
            };
            var tuple = TupleTypeInfo.From(type);
            if (entryType is null && tuple is null)
                yield break;
            var argumentOwnership = saveData.values.ContainsKey(id) ? NeoValueOwnership.Save
                : data.values.ContainsKey(id) ? NeoValueOwnership.Asset : ownership;
            if (!TryGetValue(argumentOwnership, id, out MemberValue? argumentRow))
                yield break;
            if (tuple is not null && argumentRow is ArrayMemberValue tupleRow)
            {
                for (int element = 0; element < (tupleRow.value?.Length ?? 0) && element < tuple.elements.Length; element++)
                    yield return (tupleRow.value![element], tuple.elements[element].typeInfo);
            }
            if (entryType is null)
                yield break;
            if (type.type is MemberKind.List or MemberKind.Set && argumentRow is ArrayMemberValue array)
            {
                foreach (var childId in array.value ?? System.Array.Empty<string>())
                    yield return (childId, entryType);
                foreach (var childId in EnumerateContainerMemberValueIds(argumentOwnership, id))
                    yield return (childId, entryType);
            }
            else if (type.type == MemberKind.Dictionary && argumentRow is ObjectMemberValue dictionary
                && dictionary.value is not null)
            {
                TypeInfo? keyType = type is FunctionArgumentTypeInfo argumentType
                    ? argumentType.keyTypeInfo : (type as CollectionTypeInfo)?.keyTypeInfo;
                foreach (var pair in dictionary.value)
                {
                    if (keyType is not null)
                        yield return (pair.Key, keyType);
                    yield return (pair.Value, entryType);
                }
            }
        }

        /// <summary>
        /// Loads the grids whose objects <paramref name="rows"/> were
        /// constructed with, before those rows replay. A stored instance names
        /// its arguments by id alone. Loading them first keeps the replay order
        /// the project has with every grid loaded.
        /// </summary>
        private void LoadArgumentPartitions(IEnumerable<MemberValue> rows, NeoWritePlan? plan = null)
        {
            // An argument list inside a grid shows its entries once that grid loads.
            while (loadedPartitionRowIds.Count < data.valuePartitions.Count)
            {
                HashSet<string>? mapKeys;
                if (plan is null)
                    mapKeys = UnloadedArgumentPartitions(rows);
                else
                    using (ReadCandidate(plan))
                        mapKeys = UnloadedArgumentPartitions(rows);
                if (mapKeys is null)
                    return;
                // Loading one can load another, which is then a no-op.
                foreach (string mapKey in mapKeys)
                    LoadValuePartition(mapKey);
            }
        }

        private HashSet<string>? UnloadedArgumentPartitions(IEnumerable<MemberValue> rows)
        {
            HashSet<string>? mapKeys = null;
            var pending = new Queue<(string id, TypeInfo type)>();
            var visited = new HashSet<string>();
            foreach (MemberValue row in rows)
            {
                if (row is not ObjectMemberValue { constructorArgs: { Count: > 0 } } root
                    || root.instanceConstructorId is not string constructorId
                    || !data.constructors.TryGetValue(constructorId, out var constructor)
                    || AwaitsPartition(root))
                    continue;
                for (int index = 0; index < constructor.argumentTypes.Length; index++)
                {
                    if (root.constructorArgs.TryGetValue(ConstructorParameterId(constructor, index), out var token)
                        && ConstructorArgumentRowId(token) is string id
                        && MayNameRow(constructor.argumentTypes[index], id))
                        pending.Enqueue((id, constructor.argumentTypes[index]));
                }
                while (pending.Count > 0)
                {
                    var (id, type) = pending.Dequeue();
                    if (!visited.Add(id))
                        continue;
                    TryGetValue(id, out MemberValue? argument);
                    if (UnloadedPartitionOf(id, argument) is { } mapKey)
                        (mapKeys ??= new HashSet<string>()).Add(mapKey);
                    foreach (var entry in EnumerateArgumentEntries(id, type, PersistedOwnership))
                        pending.Enqueue(entry);
                }
            }
            return mapKeys;

            // An open parameter can hold text, which no partition should be searched for.
            static bool MayNameRow(TypeInfo type, string id) =>
                type.type == MemberKind.Generic
                    ? System.Guid.TryParse(id, out _)
                    : NeoTypeSources.ConstructorArgumentStoresRow(type);
        }

        // An inference that reached this row passes its walk: an argument can hold
        // the row it was passed to, as a list its constructor adds `this` to does.
        private Member? InferConstructedRow(string valueId, MemberInferenceWalk? ancestors)
        {
            Member? member;
            if (ancestors is null)
                TryInferMemberForValueId(valueId, out member);
            else
                TryInferMemberForValueId(valueId, ancestors, out member, ownership: null);
            return member;
        }

        private bool TryResolveConstructorReferenceMember(
            ObjectMemberValue row, string valueId, MemberInferenceWalk ancestors, out ClassMember member)
        {
            member = null!;
            if (row.constructorArgs is null || row.instanceConstructorId is not string constructorId
                || !data.constructors.TryGetValue(constructorId, out var constructor))
                return false;
            foreach (var (id, type) in EnumerateTypedConstructorReferences(row, NeoValueOwnership.Session, ancestors: ancestors))
            {
                if (id != valueId)
                    continue;
                if (type.type is not (MemberKind.Class or MemberKind.Interface or MemberKind.Object))
                    return false;
                string? classId = type is ClassTypeInfo classType ? classType.classId
                    : type is FunctionArgumentTypeInfo argument ? argument.classId : null;
                if (type.type is MemberKind.Interface or MemberKind.Object && TryGetValue(valueId, out ObjectMemberValue? value))
                    classId = value.classId;
                if (classId is null)
                    continue;
                member = new ClassMember
                {
                    id = constructorId + ":" + valueId,
                    name = constructorId,
                    kind = MemberKind.Class,
                    DeclaredClassId = classId,
                    Requirement = type.required ? NeoMemberRequirementKind.Required : NeoMemberRequirementKind.Optional,
                };
                return true;
            }
            return false;
        }

        // Collection inputs have no schema field to provide entry placement.
        // Walk their raw containers to the recipe, then use its declared type;
        // this does not turn replay references into ownership relationships.
        private bool TryResolveConstructorCollectionEntry(string valueId, MemberInferenceWalk ancestors, out ClassMember member)
        {
            var pending = new Queue<string>();
            var visited = new HashSet<string>();
            pending.Enqueue(valueId);
            while (pending.Count > 0)
            {
                string id = pending.Dequeue();
                if (!visited.Add(id))
                    continue;
                if (TryGetValue(id, out MemberValue? row) && !string.IsNullOrEmpty(row.containerId))
                    pending.Enqueue(row.containerId!);
                foreach (var parent in ReplayInferenceParents(id))
                {
                    if (parent.Value is ObjectMemberValue obj
                        && TryResolveConstructorReferenceMember(obj, valueId, ancestors, out member))
                        return true;
                    if (parent.Value is ArrayMemberValue
                        || parent.Value is ObjectMemberValue { classId: null })
                        pending.Enqueue(parent.Key);
                }
            }
            member = null!;
            return false;
        }
    }
}
