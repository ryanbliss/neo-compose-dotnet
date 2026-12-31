// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using Member = NeoCompose.Runtime.Json.Member;

namespace NeoCompose.Runtime
{
    public static partial class NeoGeneratedTypesSupport
    {
        internal static void InvalidateConstructorSchemaCaches(NeoClient client) => ConstructorSchemaCaches.Remove(client);

        /// <summary>Which declaration owns each initializer. Derived only from the export.</summary>
        internal sealed class ConstructorInitializerIndex
        {
            internal readonly Dictionary<InitializerBody, string> membersByInitializer = new();
            internal readonly Dictionary<string, List<string>> declaringClasses = new(StringComparer.Ordinal);
            internal readonly Dictionary<string, string> containerMembers = new(StringComparer.Ordinal);
            internal DefaultRowIndex? rows;
        }

        // Only initializers nested in aggregate defaults and action rows
        // depend on which value partitions are currently loaded.
        internal sealed class DefaultRowIndex
        {
            internal readonly int epoch;
            internal readonly Dictionary<InitializerBody, string> membersByInitializer = new();
            internal readonly Dictionary<string, string> membersByActionValue = new(StringComparer.Ordinal);

            internal DefaultRowIndex(int epoch) => this.epoch = epoch;
        }

        /// <summary>
        /// The arguments each constructor of a declared chain was prepared
        /// with, aligned with the chain's links from the constructed class
        /// down. Preparation stops at the first base clause that reads
        /// <c>this</c>: its arguments only exist once member initialization
        /// has run. A single-link chain allocates nothing.
        /// </summary>
        internal readonly struct ConstructorChainArguments
        {
            private readonly NeoResolvedConstructorLink? link;
            private readonly object?[]? root;
            private readonly object?[]?[]? bases;

            internal ConstructorChainArguments(
                NeoResolvedConstructorLink link,
                object?[]? root,
                object?[]?[]? bases)
            {
                this.link = link;
                this.root = root;
                this.bases = bases;
            }

            /// <summary>The arguments prepared <paramref name="depth"/> links below the constructed class.</summary>
            internal object?[]? At(int depth) => depth == 0
                ? root
                : bases is not null && depth <= bases.Length ? bases[depth - 1] : null;

            internal bool TryGet(string classId, out object?[]? arguments)
            {
                NeoResolvedConstructorLink? current = link;
                for (int depth = 0; current is not null; depth++)
                {
                    if (current.record?.classId == classId)
                    {
                        arguments = At(depth);
                        return arguments is not null;
                    }
                    current = current.baseLink;
                }
                arguments = null;
                return false;
            }
        }

        private static ConstructorChainArguments PrepareConstructorInitializerArguments(
            NeoClient client,
            NeoResolvedConstructorLink link,
            object?[] values,
            IReadOnlyDictionary<string, NeoGenericEnvEntry> instanceEnv,
            NeoScript.NSGetterEvaluator.Context ctx)
        {
            if (link.record is null && link.baseLink is null)
                return default;
            if (link.baseLink?.record is null)
                return new ConstructorChainArguments(link, values, null);
            int baseCount = 0;
            for (NeoResolvedConstructorLink? baseLink = link.baseLink; baseLink?.record is not null; baseLink = baseLink.baseLink)
                baseCount++;
            var bases = new object?[]?[baseCount];
            object?[] root = values;
            ConstructorSchemaCache cache = ConstructorSchemaCaches.GetOrCreateValue(client);
            NeoResolvedConstructorLink current = link;
            for (int depth = 0; depth < baseCount; depth++)
            {
                if (current.record is ConstructorRecord record && BaseArgumentsReadThis(cache, record))
                    break;
                values = EvaluateDeclaredBaseArguments(client, instanceEnv, current, values, null, ctx);
                bases[depth] = values;
                current = current.baseLink!;
            }
            return new ConstructorChainArguments(link, root, bases);
        }

        private static bool BaseArgumentsReadThis(ConstructorSchemaCache cache, ConstructorRecord record)
        {
            lock (cache.gate)
            {
                if (!cache.baseReadsThis.TryGetValue(record, out bool readsThis))
                {
                    // Compiled IR is immutable. Inspect each constructor once
                    // through its typed graph, without serializing a second
                    // JSON tree or mistaking object-shaped literal data for IR.
                    readsThis = Array.Exists(record.compiledBaseArguments ?? Array.Empty<FunctionWithReturnType>(), body => body.parameters is { Length: > 0 }
                            && NeoScript.NeoScriptIrWalker.AnyPointer(
                                body.instructions,
                                pointer => pointer is VariablePointer variable
                                    && variable.variableId == body.parameters[0].id));
                    cache.baseReadsThis.Add(record, readsThis);
                }
                return readsThis;
            }
        }

        private static string? ResolveInitializerOwner(NeoClient client, InitializerBody init, Member member, string? constructedClassId) =>
            constructedClassId is null
                ? null
                : ResolveInitializerOwner(client, init, member, client.ResolveClassInheritanceChain(constructedClassId));

        /// <summary>
        /// The class on <paramref name="chain"/> that declares the initializer,
        /// or with no chain the class that first places it.
        /// </summary>
        private static string? ResolveInitializerOwner(NeoClient client, InitializerBody init, Member member, IList<NeoSchemaClass>? chain)
        {
            ConstructorInitializerIndex index = InitializerIndex(client);
            string? memberId = index.membersByInitializer.GetValueOrDefault(init)
                ?? DefaultRows(client, index).membersByInitializer.GetValueOrDefault(init)
                ?? member.id;
            // Most initializers resolve at their own member, so the cycle
            // guard is only built once the walk moves to a second member.
            HashSet<string>? seen = null;
            while (memberId is not null)
            {
                if (index.declaringClasses.TryGetValue(memberId, out List<string>? owners))
                {
                    if (chain is null)
                        return owners[0];
                    // Indexed: an interface foreach would box its enumerator per call.
                    for (int level = 0; level < chain.Count; level++)
                    {
                        string classId = chain[level].id;
                        if (owners.Contains(classId))
                            return classId;
                    }
                }
                string? next;
                if (index.containerMembers.TryGetValue(memberId, out string? container))
                    next = container;
                else
                    next = client.TryGetMember(memberId, out Member? declaration) ? declaration.extendsMemberId : null;
                if (next is null)
                    return null;
                seen ??= new HashSet<string>(StringComparer.Ordinal) { memberId };
                if (!seen.Add(next))
                    return null;
                memberId = next;
            }
            return null;
        }

        private static IReadOnlyList<string> DeclaringClassIds(NeoClient client, string memberId)
        {
            ConstructorInitializerIndex index = InitializerIndex(client);
            return index.declaringClasses.TryGetValue(memberId, out List<string>? owners) ? owners : Array.Empty<string>();
        }

        /// <summary>
        /// The declaring constructor's arguments for an initializer no instance
        /// is constructing, mirroring the TS <c>declarationInitializerArgumentValues</c>:
        /// its parameter defaults, or nulls when a parameter has no default
        /// and the body never reads one. Null when the initializer's class
        /// declares no required constructor.
        /// </summary>
        private static object?[]? DeclarationInitializerArguments(NeoClient client, InitializerBody init, Member member, out string? owner)
        {
            owner = ResolveInitializerOwner(client, init, member, chain: null);
            if (owner is null
                || client.classes[owner].requiredConstructorId is not string constructorId
                || !client.TryGetConstructor(constructorId, out ConstructorRecord? constructor))
                return null;
            FunctionArgumentTypeInfo[] parameters = constructor.argumentTypes;
            var arguments = new object?[parameters.Length];
            if (NeoParameterDefaults.NonDefaultedCount(parameters) == 0)
            {
                string subject = $"Constructor '{constructorId}'";
                for (int i = 0; i < parameters.Length; i++)
                    arguments[i] = NeoScript.NSGetterEvaluator.ParameterDefault(client, parameters[i], parameters[i], subject);
                return arguments;
            }
            if (ReadsConstructorParameter(client, init.compiled!))
                throw new InvalidOperationException($"Initializer '{member.name}' reads a constructor parameter of '{owner}' that has no default, and no '{owner}' is being constructed.");
            return arguments;
        }

        private static bool ReadsConstructorParameter(NeoClient client, FunctionWithReturnType body)
        {
            ConstructorSchemaCache cache = ConstructorSchemaCaches.GetOrCreateValue(client);
            lock (cache.gate)
            {
                if (cache.initializerReadsParameter.TryGetValue(body, out bool reads))
                    return reads;
                // Parameters are __this__, __root__, then the constructor's arguments.
                var parameterIds = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 2; i < body.parameters.Length; i++)
                    parameterIds.Add(body.parameters[i].id);
                try
                {
                    reads = NeoScript.NeoScriptIrWalker.AnyPointer(
                        body.instructions,
                        pointer => pointer is VariablePointer variable && parameterIds.Contains(variable.variableId));
                }
                catch (NotSupportedException)
                {
                    reads = true;
                }
                cache.initializerReadsParameter.Add(body, reads);
                return reads;
            }
        }

        internal static string? InitializerActionOwnerMember(NeoClient client, MemberValue row)
        {
            DefaultRowIndex index = DefaultRows(client, InitializerIndex(client));
            string? lexicalMember = null;
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (visited.Add(row.id))
            {
                if (index.membersByActionValue.TryGetValue(row.id, out string? scope))
                    lexicalMember = scope;
                if (row.sourceValueId is not string source || !client.values.TryGetValue(source, out var sourceRow))
                    break;
                row = sourceRow;
            }
            if (lexicalMember is null || !client.TryGetMember(lexicalMember, out Member? member)
                || member.Modifier == NeoMemberModifierKind.Static)
                return null;
            return lexicalMember;
        }

        private static ConstructorInitializerIndex InitializerIndex(NeoClient client)
        {
            NeoAuthoredIndexes shared = client.AuthoredIndexes;
            lock (shared)
                return shared.initializers ??= BuildConstructorInitializerIndex(client);
        }

        private static DefaultRowIndex DefaultRows(NeoClient client, ConstructorInitializerIndex index)
        {
            lock (client.AuthoredIndexes)
            {
                // Another client of the same project can load or unload default rows.
                int epoch = client.ProjectDataForRuntime.valuesEpoch;
                if (index.rows is null || index.rows.epoch != epoch)
                    index.rows = BuildDefaultRowIndex(client, epoch);
                return index.rows;
            }
        }

        private static ConstructorInitializerIndex BuildConstructorInitializerIndex(NeoClient client)
        {
            var index = new ConstructorInitializerIndex();
            foreach (var c in client.classes.Values)
                foreach (var memberId in c.schema.Values)
                {
                    if (!index.declaringClasses.TryGetValue(memberId, out List<string>? owners))
                        index.declaringClasses.Add(memberId, owners = new List<string>());
                    owners.Add(c.id);
                }
            foreach (var member in client.members.Values)
            {
                // Resolved overrides may share a base declaration's initializer.
                // Its lexical declaration, not dictionary iteration order, wins.
                var init = InitializerOf(member);
                if (init is not null && member.DeclaresWireField("defaultValue"))
                    index.membersByInitializer[init] = member.id;
                string? entryId = member is ListMember list ? list.entryMemberId : member is DictionaryMember dict ? dict.entryMemberId : null;
                if (entryId is not null)
                    index.containerMembers.TryAdd(entryId, member.id);
                if (member is DictionaryMember { keyMemberId: string keyId })
                    index.containerMembers.TryAdd(keyId, member.id);
            }
            return index;
        }

        private static DefaultRowIndex BuildDefaultRowIndex(NeoClient client, int epoch)
        {
            var index = new DefaultRowIndex(epoch);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in client.members.Values)
            {
                if (InitializerOf(member) is not null)
                    continue;
                // Only owning aggregate defaults introduce lexical row scopes.
                if (member is not ClassMember && member is not ListMember && member is not DictionaryMember && member is not TupleMember)
                    continue;
                var root = MemberValueFactory.CreateFromDefault(member, "initializer-index", default, default);
                if (root is null)
                    continue;
                // A default root reads its entries as its member reads them (P127 §12.1).
                root.typeSource = NeoTypeSources.DefaultRootTypeSource(client, member, root);
                Walk(root, member, member.id);
            }
            return index;

            void Visit(string id, Member? owner, string lexicalMemberId)
            {
                if (owner is null || !seen.Add(id) || !client.values.TryGetValue(id, out MemberValue? row))
                    return;
                if (row is ActionMemberValue)
                    index.membersByActionValue.TryAdd(id, lexicalMemberId);
                if (row.init is not null)
                {
                    index.membersByInitializer.TryAdd(row.init, lexicalMemberId);
                    return;
                }
                Walk(row, owner, lexicalMemberId);
            }
            void Walk(MemberValue row, Member owner, string lexicalMemberId)
            {
                if (row is ObjectMemberValue && owner is ClassMember or DictionaryMember)
                    foreach (var child in client.EnumerateOwnedChildLinks(row, owner))
                        Visit(child.valueId, child.member, lexicalMemberId);
                else if (row is ArrayMemberValue tupleRow && tupleRow.value is not null && owner is TupleMember tuple)
                    for (int position = 0; position < tupleRow.value.Length; position++)
                        Visit(tupleRow.value[position], client.TryResolveTupleElementMember(tuple, row, position), lexicalMemberId);
                else if (row is ArrayMemberValue array && array.value is not null && owner is ListMember list && client.TryGetMember(list.entryMemberId, out Member? entry))
                    foreach (string id in array.value)
                        Visit(id, entry, lexicalMemberId);
            }
        }
    }
}
