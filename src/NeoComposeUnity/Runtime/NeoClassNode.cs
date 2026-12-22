// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using GenericBindingsKey = NeoCompose.Runtime.NeoGeneratedTypesSupport.GenericBindingsKey;

namespace NeoCompose.Runtime
{
    /// <summary>
    /// One class of the exported schema, resolved once: its inheritance chain,
    /// its merged instance members with their member records, and each member
    /// by schema key. Readers hold the node and its entries instead of looking
    /// class and member ids up again. Built on first use per class id and
    /// dropped with the client's other schema caches.
    /// </summary>
    internal sealed class NeoClassNode
    {
        private readonly Dictionary<string, int> surfaceIndexByKey;
        private Dictionary<string, MergedSchemaEntry>? surfaceByKeyIgnoreCase;
        private HashSet<string>? ancestorIds;
        private Dictionary<string, string>? keysByMemberId;
        private string[]? templatedKeys;
        internal ClassMember? LastUnplacedMember;
        private string? generatedClassId;
        private int typeRevision;
        private bool resolvedStorage;
        private NeoValueOwnership? allowedStorage;

        internal NeoValueOwnership? AllowedStorage
        {
            get
            {
                if (!resolvedStorage)
                {
                    for (int i = 0; i < Chain.Count; i++)
                    {
                        allowedStorage = NeoMemberStorageResolution.ToOwnership(NeoMemberStorageResolution.Validate(Chain[i].allowedStorage));
                        if (allowedStorage.HasValue)
                            break;
                    }
                    resolvedStorage = true;
                }
                return allowedStorage;
            }
        }

        // Keep the actual schema and dispatch on the row. Only the wrapper
        // selection uses the nearest class compiled into this project.
        internal string GeneratedClassId(NeoTypeArguments types)
        {
            if (generatedClassId is not null && typeRevision == types.RegistrationRevision)
                return generatedClassId;
            string id = Id;
            foreach (var declaration in Chain)
            {
                if (!types.TryGetClassType(declaration.id, out _))
                    continue;
                if (!declaration.IsAbstract && declaration.genericParams is not { Count: > 0 })
                    id = declaration.id;
                break;
            }
            typeRevision = types.RegistrationRevision;
            return generatedClassId = id;
        }

        // What the type-source walk has read of this class (NeoTypeSources).
        internal NeoTypeSources.ClassPlacements? typeSourcePlacements;

        internal (TypeBinding Source, IReadOnlyDictionary<string, NeoGenericEnvEntry> Environment) LastSourceEnvironment;

        private bool checkedClosedEnvironment;
        private IReadOnlyDictionary<string, NeoGenericEnvEntry>? closedEnvironment;
        private Dictionary<Member, Member?>? closedOwnedMembers;

        // Shared by every row of the class. A stored override binds its
        // ancestor's member, even when dispatch uses the override's id.
        internal string? KeyForChild(string memberId)
        {
            if (keysByMemberId is null)
            {
                keysByMemberId = new(Surface.Count, System.StringComparer.Ordinal);
                foreach (var entry in Surface)
                    if (entry.member is { } member)
                        keysByMemberId.TryAdd(member.id, entry.schemaKey);
            }
            return keysByMemberId.GetValueOrDefault(memberId);
        }

        /// <summary>The keys of the string fields that declare text variables, usually none.</summary>
        internal string[] TemplatedKeys
        {
            get
            {
                if (templatedKeys is null)
                {
                    List<string>? keys = null;
                    foreach (var entry in Surface)
                        if (entry.member is StringMember { textVariables: not null })
                            (keys ??= new()).Add(entry.schemaKey);
                    templatedKeys = keys?.ToArray() ?? System.Array.Empty<string>();
                }
                return templatedKeys;
            }
        }

        // A closed named class fixes these types for every instance. Open
        // classes still need each row's stamp and its placement arguments.
        internal Member? ResolveClosedOwnedMember(NeoClient client, Member member)
        {
            if (!client.members.TryGetValue(member.id, out var canonical)
                || !ReferenceEquals(member, canonical))
                return null;
            if (!checkedClosedEnvironment)
            {
                var environment = NeoGenericResolution.ResolveEnv(Chain);
                if (environment.Count > 0 && NeoGenericResolution.FirstUnboundParamId(environment) is null)
                    closedEnvironment = environment;
                checkedClosedEnvironment = true;
            }
            if (closedEnvironment is null)
                return null;
            closedOwnedMembers ??= new(NeoScript.NSGetterEvaluator.ReferenceEqualityComparer.Instance);
            if (closedOwnedMembers.TryGetValue(member, out var resolved))
                return resolved;
            bool bound = true;
            foreach (string paramId in NeoGenericResolution.ReferencedGenericParams(client, member))
            {
                if (!closedEnvironment.TryGetValue(paramId, out var binding) || !binding.IsBound)
                {
                    bound = false;
                    break;
                }
            }
            resolved = bound ? NeoGenericResolution.SubstituteOwnedMember(client, member, closedEnvironment) : null;
            closedOwnedMembers[member] = resolved;
            return resolved;
        }

        // A slot and a stamp can close an open class the same way on many
        // rows. Keep only a bounded set of those substitutions per schema.
        private Dictionary<(Member, GenericBindingsKey, IReadOnlyDictionary<string, NeoGenericEnvEntry>?), Member>? placedMembers;

        internal Member ResolvePlacedMember(
            NeoClient client, MemberValue row, Member? slot, Member member, bool readsOwnerParams,
            Dictionary<MemberValue, IReadOnlyDictionary<string, NeoGenericEnvEntry>>? environments)
        {
            var arguments = client.SlotClassArguments(slot as ClassMember, Id, row.genericBindings);
            var key = new GenericBindingsKey(arguments);
            var owner = slot?.ownerEnvironment;
            if (placedMembers is not null && placedMembers.TryGetValue((member, key, owner), out var cached))
                return cached;
            if (environments is null || !environments.TryGetValue(row, out var environment))
            {
                environment = NeoGenericResolution.ResolveInstanceEnv(Chain, arguments, client, owner);
                if (environments is not null)
                    environments[row] = environment;
            }
            // Metadata scans can precede a closed owning placement.
            if (member is GenericMember generic
                && (!environment.TryGetValue(generic.genericParamId, out var binding) || !binding.IsBound))
                return member;
            Member resolved = NeoGenericResolution.SubstituteOwnedMember(client, member, environment, readsOwnerParams);
            if ((placedMembers is null || placedMembers.Count < 64)
                && client.members.TryGetValue(member.id, out var canonical) && ReferenceEquals(member, canonical))
            {
                (placedMembers ??= new())[(member, key.Snapshot(), owner)] = resolved;
            }
            return resolved;
        }

        internal MergedSchemaEntry? SurfaceMemberIgnoreCase(string key)
        {
            if (surfaceByKeyIgnoreCase is null)
            {
                surfaceByKeyIgnoreCase = new(System.StringComparer.OrdinalIgnoreCase);
                foreach (var entry in Surface)
                    surfaceByKeyIgnoreCase.TryAdd(entry.schemaKey, entry);
            }
            return surfaceByKeyIgnoreCase.GetValueOrDefault(key);
        }

        internal NeoClassNode(
            NeoClient client,
            string id,
            IList<NeoSchemaClass> chain,
            IReadOnlyDictionary<string, Member> members,
            NeoLifecycleHooks hooks)
        {
            Id = id;
            Chain = chain;
            var ownParamIds = new List<string>();
            for (int level = 0; level < chain.Count; level++)
            {
                if (chain[level].genericParams is not { Count: > 0 } declared)
                    continue;
                DeclaresParam = true;
                if (level == 0)
                {
                    foreach (GenericParamDeclaration param in declared)
                        ownParamIds.Add(param.id);
                }
            }
            OwnParamIds = ownParamIds.Count == 0 ? System.Array.Empty<string>() : ownParamIds.ToArray();
            IList<MergedSchemaEntry> merged = NeoSchemaClassInheritance.MergeSchemas(chain);
            var surface = new List<MergedSchemaEntry>(merged.Count);
            surfaceIndexByKey = new Dictionary<string, int>(
                merged.Count,
                System.StringComparer.Ordinal);
            foreach (MergedSchemaEntry entry in merged)
            {
                members.TryGetValue(entry.memberId, out Member? member);
                entry.member = member is null ? null : NeoInterfaceDispatch.Of(client).StoredMember(member);
                if (!NeoSchemaClassInheritance.IsInstanceMember(member))
                    continue;
                surfaceIndexByKey.TryAdd(entry.schemaKey, surface.Count);
                surface.Add(entry);
            }
            Surface = surface;
            Effects = CollectEffects(surface);
            if (hooks != NeoLifecycleHooks.None)
                hookMembers = CollectHooks(ref hooks);
            Hooks = hooks;
            Tracked = Effects.Length != 0 || (hooks & NeoLifecycleHooks.Data) != 0;
        }

        // The most-derived member of each hook, by bit position. A bit whose
        // member is not an instance function implements nothing to call.
        private MergedSchemaEntry?[] CollectHooks(ref NeoLifecycleHooks hooks)
        {
            var members = new MergedSchemaEntry?[NeoLifecycleHookTable.Count];
            for (int i = 0; i < NeoLifecycleHookTable.Count; i++)
            {
                var hook = (NeoLifecycleHooks)(1u << i);
                if ((hooks & hook) == 0)
                    continue;
                if (SurfaceMember(NeoLifecycleHookTable.MemberName(i)) is { member: NSFunctionMember } entry)
                    members[i] = entry;
                else
                    hooks &= ~hook;
            }
            return members;
        }

        // A surface entry is the class's most-derived record of its key, so
        // its resolved effect is this class's (P97 §1.4).
        private static MergedSchemaEntry[] CollectEffects(List<MergedSchemaEntry> surface)
        {
            List<MergedSchemaEntry>? effects = null;
            foreach (MergedSchemaEntry entry in surface)
            {
                if (entry.member is NSFunctionMember { Effect: not NeoEffectKind.None })
                    (effects ??= new List<MergedSchemaEntry>()).Add(entry);
            }
            return effects?.ToArray() ?? System.Array.Empty<MergedSchemaEntry>();
        }

        internal string Id
        {
            get;
        }

        /// <summary>False once the schema caches dropped the node; a holder resolves the class again.</summary>
        internal bool live = true;

        /// <summary>Child-first: the class itself, then each ancestor. Empty when the id names no class.</summary>
        internal IList<NeoSchemaClass> Chain
        {
            get;
        }

        /// <summary>The class's own type params, in declaration order.</summary>
        internal string[] OwnParamIds
        {
            get;
        }

        /// <summary>Whether the class or an ancestor declares a type param.</summary>
        internal bool DeclaresParam
        {
            get;
        }

        /// <summary>Whether <paramref name="classId"/> is this class or one of its ancestors.</summary>
        internal bool Extends(string classId)
        {
            if (ancestorIds is null)
            {
                ancestorIds = new HashSet<string>(System.StringComparer.Ordinal);
                foreach (var ancestor in Chain)
                    ancestorIds.Add(ancestor.id);
            }
            return ancestorIds.Contains(classId);
        }

        /// <summary>Every instance member, static declarations excluded.</summary>
        internal IList<MergedSchemaEntry> Surface
        {
            get;
        }

        /// <summary>The functions the runtime runs for every live instance (P97).</summary>
        internal MergedSchemaEntry[] Effects
        {
            get;
        }

        /// <summary>The lifecycle hooks the class implements (P98 §4.1).</summary>
        internal NeoLifecycleHooks Hooks
        {
            get;
        }

        private readonly MergedSchemaEntry?[]? hookMembers;

        /// <summary>The member that implements one of <see cref="Hooks"/>.</summary>
        internal MergedSchemaEntry HookMember(NeoLifecycleHooks hook) =>
            hookMembers![NeoLifecycleHookTable.IndexOf(hook)]!;

        /// <summary>Whether the runtime tracks the class's live instances: it has effects, OnLoad or OnUnload.</summary>
        internal bool Tracked
        {
            get;
        }

        internal MergedSchemaEntry? SurfaceMember(string schemaKey) =>
            surfaceIndexByKey.TryGetValue(schemaKey, out int index) ? Surface[index] : null;

        // Ordering a row's stored members costs their count squared.
        private const int SparseFieldLimit = 32;

        /// <summary>
        /// Whether a class row stores few enough of its class's
        /// members to visit by the keys it
        /// stores. The class indexes its members by ordinal key, so a row
        /// that compares keys any other way is read member by member.
        /// </summary>
        internal bool StoresFew<T>(Dictionary<string, T> fields) =>
            fields.Count <= SparseFieldLimit
            && fields.Count * 2 < Surface.Count
            && (ReferenceEquals(fields.Comparer, EqualityComparer<string>.Default)
                || ReferenceEquals(fields.Comparer, System.StringComparer.Ordinal));

        /// <summary>
        /// Writes the <see cref="Surface"/> index of each member
        /// <paramref name="fields"/> names into <paramref name="indexes"/>,
        /// ascending, and returns how many it wrote. A sparse row stores few
        /// of its class's members, so a reader visits those it stores, in
        /// surface order, without probing the row for every member.
        /// </summary>
        internal int SurfaceIndexes<T>(Dictionary<string, T> fields, System.Span<int> indexes)
        {
            int count = 0;
            foreach (var field in fields)
            {
                if (!surfaceIndexByKey.TryGetValue(field.Key, out int index))
                    continue;
                int at = count++;
                while (at > 0 && indexes[at - 1] > index)
                {
                    indexes[at] = indexes[at - 1];
                    at--;
                }
                indexes[at] = index;
            }
            return count;
        }
    }
}
