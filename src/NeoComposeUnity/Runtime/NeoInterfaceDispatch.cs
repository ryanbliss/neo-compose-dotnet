// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;

namespace NeoCompose.Runtime
{
    /// <summary>Interface graphs and accessor mappings, scoped to the client's schema.</summary>
    internal sealed class NeoInterfaceDispatch
    {
        private readonly NeoClient client;
        private readonly object schema;
        private readonly bool schemaValidation;
        private readonly bool readsScriptTypes;
        private readonly Dictionary<TypeBinding, List<TypeBinding>> closures = new();
        private readonly Dictionary<(TypeBinding, TypeBinding), bool> primitiveConformance = new();
        private readonly Dictionary<TypeBinding, bool> ownEquatable = new();

        internal bool ImplementsOwnEquatable(TypeBinding type)
        {
            if (type.Head?.Type != MemberKind.Class)
                return false;
            type = DispatchIdentity(type);
            if (ownEquatable.TryGetValue(type, out bool cached))
                return cached;
            string equatable = NeoPrimitiveConformance.InterfaceId("IEquatable`1");
            foreach (var item in Closure(type))
                if (item.Head!.InterfaceId == equatable)
                    foreach (var argument in item.BindingMap!.Values)
                        if (DispatchIdentity(argument).Equals(type))
                            return ownEquatable[type] = true;
            return ownEquatable[type] = false;
        }
        private readonly Dictionary<TypeBinding, IReadOnlyList<TypeBinding>> annotatedClosures = new();
        private readonly Dictionary<TypeBinding, List<TypeBinding>> classes = new();
        private readonly Dictionary<TypeBinding, IReadOnlyDictionary<string, NeoGenericEnvEntry>> environments = new();
        private readonly Dictionary<(string, string?), NSGetterEvaluator.DelegateTarget> delegateFunctions = new();
        private NSGetterEvaluator.DelegateTarget? lastDelegateFunction;
        private readonly Dictionary<(string, string, string), Member> accessors = new();
        private readonly Dictionary<(TypeBinding, TypeBinding, string, string, bool), (Implementation? Answer, string? Ambiguity)> mappings = new();
        private readonly Dictionary<(string, string), (string Name, InterfaceMember Member)> declarations = new();
        private readonly HashSet<string> indexedInterfaces = new();
        private readonly Dictionary<string, Dictionary<string, List<Member>>> explicitByClass = new();
        private readonly Dictionary<string, Dictionary<string, List<Member>>> ownFunctionsByName = new();
        private readonly Dictionary<string, string> classSchemaKeys = new();
        private readonly Dictionary<(TypeBinding, TypeBinding, string, string), Implementation?> classMappings = new();

        internal sealed class Implementation
        {
            internal readonly string MemberId;
            internal readonly string? ImplicitMemberId;
            internal readonly TypeBinding? InterfaceConstruction;
            internal readonly TypeBinding? StaticConstruction;
            internal readonly string? PrimitiveMember;
            internal readonly TypeBinding? PrimitiveType;
            internal NSGetterEvaluator.CallSiteTarget? CallTarget;
            // The sites that read a field implementation and call a static one.
            // A site built per call would never hit its cache, and the client
            // would hold every one of them until its schema changed.
            internal CallGetterPointer? FieldSite;
            // The implementing member, read once: a dispatch and its answers
            // live for one schema resolution.
            private Member? member;
            private bool memberRead;
            internal Dictionary<TypeParameterStaticOperation, CallFunctionPointer>? StaticCalls;
            internal Implementation(string memberId, TypeBinding? interfaceConstruction = null, TypeBinding? staticConstruction = null, string? primitiveMember = null, TypeBinding? primitiveType = null, string? implicitMemberId = null)
            {
                MemberId = memberId;
                ImplicitMemberId = implicitMemberId;
                InterfaceConstruction = interfaceConstruction;
                StaticConstruction = staticConstruction;
                PrimitiveMember = primitiveMember;
                PrimitiveType = primitiveType;
            }

            /// <summary>The member <see cref="MemberId"/> names, or null when the schema has none.</summary>
            internal Member? Member(NeoClient client)
            {
                if (!memberRead)
                {
                    client.TryGetMember(MemberId, out member);
                    memberRead = true;
                }
                return member;
            }
        }

        private NeoInterfaceDispatch(NeoClient client, bool schemaValidation = false, bool readsScriptTypes = false)
        {
            this.client = client;
            this.schemaValidation = schemaValidation;
            this.readsScriptTypes = readsScriptTypes;
            schema = client.SchemaResolution;
        }

        // Declaration validation uses symbolic parameters and separate caches;
        // runtime dispatch continues to require fully closed constructions.
        internal static NeoInterfaceDispatch ForSchemaValidation(NeoClient client) => new(client, schemaValidation: true);

        // A requested or held type is already the type script reads: each
        // source reads a dialogue set as Set<string> where it names one (P105),
        // so a Set<NeoDialogueReference> here is a Set<U> whose U binds one
        // NeoDialogueReference, not a dialogue set.
        private TypeBinding DispatchIdentity(TypeBinding binding) => schemaValidation
            ? SchemaIdentity(binding)
            : Identity(binding);

        // A base class or interface a declaration spells, closed over its owner.
        // Runtime dispatch reads a dialogue set the declaration spells closed
        // (Box<Set<NeoDialogueReference>> as a base, IHolder<Set<NeoDialogueReference>>
        // listed) before substituting, so a Set<U> whose U binds one
        // NeoDialogueReference stays the Set<NeoDialogueReference> it is, as the
        // row's own arguments read it.
        private TypeBinding DeclaredConstruction(TypeBinding symbolic, TypeBinding owner)
        {
            TypeBinding closed = Substitute(readsScriptTypes ? NeoGenericResolution.ReadDialogueSets(symbolic) : symbolic, owner);
            return schemaValidation ? SchemaIdentity(closed) : Identity(closed);
        }

        private static TypeBinding SchemaIdentity(TypeBinding binding) => binding.Kind is TypeBindingKind.Open or TypeBindingKind.MethodParam ? binding
            : TypeBinding.Closed(binding.Head!.WithoutNames().WithRequired(
                TypeBindings.IsValueType(binding.Head) ? binding.Head.Required : true),
                TypeBindings.Map(binding.BindingMap, SchemaIdentity));

        internal static NeoInterfaceDispatch Of(NeoClient client)
        {
            // The client holds its own: every getter, call and cast reads it.
            NeoInterfaceDispatch? cache = client.interfaceDispatch;
            if (cache is null || !ReferenceEquals(cache.schema, client.SchemaResolution))
                client.interfaceDispatch = cache = new NeoInterfaceDispatch(client, readsScriptTypes: true);
            return cache;
        }

        internal static TypeBinding Identity(TypeBinding binding)
        {
            if (binding.Kind != TypeBindingKind.Closed)
                throw new NSGetterRuntimeError("An interface dispatch construction must be closed.");
            // A binding is immutable, so its identity computes once. An identity is its own answer.
            return binding.identity ??= IdentityOfClosed(binding);
        }

        private static TypeBinding IdentityOfClosed(TypeBinding binding)
        {
            var head = binding.Head!.WithoutNames();
            if (!TypeBindings.IsValueType(head))
                head = head.WithRequired(true);
            bool same = ReferenceEquals(head, binding.Head);
            Dictionary<string, TypeBinding>? arguments = null;
            if (binding.BindingMap is { } bindings)
            {
                arguments = new Dictionary<string, TypeBinding>(bindings.Count);
                foreach (var pair in bindings)
                {
                    TypeBinding argument = Identity(pair.Value);
                    same &= ReferenceEquals(argument, pair.Value);
                    arguments.Add(pair.Key, argument);
                }
            }
            if (same)
                return binding;
            TypeBinding result = TypeBinding.Closed(head, arguments);
            result.identity = result;
            return result;
        }

        internal static TypeBinding Substitute(TypeBinding binding, TypeBinding owner)
        {
            // Method parameters identify signature positions, not owner bindings.
            if (binding.Kind == TypeBindingKind.MethodParam)
                return binding;
            if (binding.IsOpen)
            {
                if (owner.Bindings?.TryGetValue(binding.Param!, out var argument) == true)
                    return argument;
                throw new NSGetterRuntimeError($"Type parameter '{binding.Param}' has no binding in '{NeoTypeNames.Of(owner)}'.");
            }
            return TypeBinding.Closed(binding.Head!, SubstituteArguments(binding.BindingMap, owner));
        }

        private static Dictionary<string, TypeBinding>? SubstituteArguments(Dictionary<string, TypeBinding>? source, TypeBinding owner)
        {
            if (source is null)
                return null;
            var bindings = new Dictionary<string, TypeBinding>(source.Count);
            foreach (var pair in source)
                bindings.Add(pair.Key, Substitute(pair.Value, owner));
            return bindings;
        }

        private TypeBinding Construct(InterfaceConstruction declared, TypeBinding owner) =>
            DeclaredConstruction(TypeBinding.Closed(new TypeHead(MemberKind.Interface, true, interfaceId: declared.interfaceId),
                declared.arguments), owner);

        internal IReadOnlyList<TypeBinding> ClassChain(TypeBinding type) => ClassChainIdentity(DispatchIdentity(type));

        private IReadOnlyList<TypeBinding> ClassChainIdentity(TypeBinding type)
        {
            if (classes.TryGetValue(type, out var found))
                return found;
            var chain = new List<TypeBinding>();
            var seen = new HashSet<string>();
            TypeBinding current = type;
            while (current.Head?.ClassId is string id && seen.Add(id))
            {
                chain.Add(current);
                var declaration = client.ProjectDataForRuntime.classes[id];
                if (declaration.extendsClassId is not string parent)
                    break;
                current = DeclaredConstruction(TypeBinding.Closed(new TypeHead(MemberKind.Class, true, classId: parent),
                    declaration.extendsGenericBindings), current);
            }
            classes[type] = chain;
            return chain;
        }

        internal IReadOnlyList<TypeBinding> PrimitiveClosure(TypeBinding type)
        {
            if (closures.TryGetValue(type, out var cached))
                return cached;
            var result = new List<TypeBinding>();
            if (NeoPrimitiveConformance.Kind(type) is not { } primitiveKind
                || type.Head is { Required: false } nullable && TypeBindings.IsValueType(nullable))
                return closures[type] = result;
            foreach (var row in NeoPrimitiveConformance.Table[primitiveKind])
            {
                if (!client.ProjectDataForRuntime.interfaces.TryGetValue(row.InterfaceId, out var declaration))
                    throw new NSGetterRuntimeError($"Canonical interface '{row.InterfaceId}' was not found.");
                var arguments = new Dictionary<string, TypeBinding>();
                for (int i = 0; i < row.Arguments.Length; i++)
                {
                    var argument = row.Arguments[i] switch
                    {
                        NeoConformanceArgumentKind.Self => type,
                        NeoConformanceArgumentKind.Int => TypeBinding.Closed(new TypeHead(MemberKind.Int, true)),
                        _ => TypeBinding.Closed(new TypeHead(MemberKind.Bool, true)),
                    };
                    arguments.Add(declaration.genericParams![i].id, argument);
                }
                result.Add(TypeBinding.Closed(new TypeHead(MemberKind.Interface, true, interfaceId: row.InterfaceId), arguments));
            }
            closures[type] = result;
            return result;
        }

        internal IReadOnlyList<TypeBinding> Closure(TypeBinding type) => ClosureIdentity(DispatchIdentity(type));

        private IReadOnlyList<TypeBinding> ClosureIdentity(TypeBinding type)
        {
            if (closures.TryGetValue(type, out var found))
                return found;
            if (NeoPrimitiveConformance.Kind(type) is not null)
                return PrimitiveClosure(type);
            var result = new List<TypeBinding>();
            var seen = new HashSet<TypeBinding>();
            var active = new HashSet<string>();
            void Visit(TypeBinding construction)
            {
                string id = construction.Head!.InterfaceId!;
                if (!active.Add(id))
                    throw new NSGetterRuntimeError($"Circular interface extension detected at '{id}'.");
                if (seen.Add(construction))
                {
                    result.Add(construction);
                    foreach (var parent in client.ProjectDataForRuntime.interfaces[id].extendsInterfaces ?? new List<InterfaceConstruction>())
                        Visit(Construct(parent, construction));
                }
                active.Remove(id);
            }
            if (type.Head!.Type == MemberKind.Interface)
                Visit(type);
            else if (type.Head.Type is MemberKind.List or MemberKind.Set or MemberKind.Dictionary)
                NeoCollectionContract.VisitInterfaces(type, client, Visit);
            else
                foreach (var owner in ClassChain(type))
                    foreach (var declared in client.ProjectDataForRuntime.classes[owner.Head!.ClassId!].implementsInterfaces ?? new List<InterfaceConstruction>())
                        Visit(Construct(declared, owner));
            closures[type] = result;
            return result;
        }

        // Stored-slot validation retains nullable annotations; dispatch identities erase them.
        internal IReadOnlyList<TypeBinding> AnnotatedClosure(TypeBinding type)
        {
            if (annotatedClosures.TryGetValue(type, out var cached))
                return cached;
            var result = new List<TypeBinding>();
            var seen = new HashSet<TypeBinding>();
            var active = new HashSet<string>();
            TypeBinding Bind(InterfaceConstruction declaration, TypeBinding owner) =>
                TypeBinding.Closed(new TypeHead(MemberKind.Interface, true, interfaceId: declaration.interfaceId),
                    SubstituteArguments(declaration.arguments, owner));
            void Visit(TypeBinding current)
            {
                string id = current.Head!.ClassId ?? current.Head.InterfaceId!;
                if (!active.Add(id))
                    throw new NSGetterRuntimeError($"Circular type inheritance at '{id}'.");
                if (seen.Add(current))
                {
                    if (current.Head.Type == MemberKind.Interface)
                    {
                        result.Add(current);
                        foreach (var parent in client.ProjectDataForRuntime.interfaces[id].extendsInterfaces ?? new())
                            Visit(Bind(parent, current));
                    }
                    else
                    {
                        var owner = client.ProjectDataForRuntime.classes[id];
                        foreach (var declared in owner.implementsInterfaces ?? new())
                            Visit(Bind(declared, current));
                        if (owner.extendsClassId is string parent)
                            Visit(TypeBinding.Closed(new TypeHead(MemberKind.Class, true, classId: parent),
                                SubstituteArguments(owner.extendsGenericBindings, current)));
                    }
                }
                active.Remove(id);
            }
            if (type.Head!.Type is MemberKind.List or MemberKind.Set or MemberKind.Dictionary)
                NeoCollectionContract.VisitInterfaces(type, client, Visit);
            else
                Visit(type);
            return annotatedClosures[type] = result;
        }

        private List<TypeBinding> Listed(TypeBinding owner)
        {
            var result = new List<TypeBinding>();
            var seen = new HashSet<TypeBinding>();
            foreach (var declared in client.ProjectDataForRuntime.classes[owner.Head!.ClassId!].implementsInterfaces ?? new List<InterfaceConstruction>())
                foreach (var entry in Closure(Construct(declared, owner)))
                    if (seen.Add(entry))
                        result.Add(entry);
            return result;
        }

        private NeoInterfaceDispatch? declaredDispatch;

        /// <summary>
        /// This dispatch over the types declarations spell, a dialogue set as
        /// <c>Set&lt;NeoDialogueReference&gt;</c>: what stored-slot validation
        /// compares against a slot's declared type, as the server does.
        /// </summary>
        internal NeoInterfaceDispatch Declared => readsScriptTypes
            ? declaredDispatch ??= new NeoInterfaceDispatch(client) : this;

        internal IReadOnlyDictionary<string, NeoGenericEnvEntry> Environment(TypeBinding construction)
        {
            // An environment types a construction's members, static storage
            // among them, so it binds the declared arguments; script reads a
            // closed parameter through CloseContextType.
            if (readsScriptTypes)
                return Declared.Environment(construction);
            if (environments.TryGetValue(construction, out var cached))
                return cached;
            var result = new Dictionary<string, NeoGenericEnvEntry>();
            var owners = construction.Head!.Type == MemberKind.Class ? ClassChain(construction) : Closure(construction);
            foreach (var owner in owners)
                foreach (var pair in owner.Bindings ?? new Dictionary<string, TypeBinding>())
                    result.TryAdd(pair.Key, NeoTypeBindings.Entry(pair.Value));
            return environments[construction] = result;
        }

        private readonly Dictionary<TypeBinding, Dictionary<string, List<TypeBinding>>> constructionsByInterface = new();

        private IReadOnlyList<TypeBinding> Constructions(TypeBinding owner, string interfaceId)
        {
            if (!constructionsByInterface.TryGetValue(owner, out var byInterface))
            {
                byInterface = new();
                foreach (var construction in ClosureIdentity(owner))
                {
                    string id = construction.Head!.InterfaceId!;
                    if (!byInterface.TryGetValue(id, out var entries))
                        byInterface[id] = entries = new();
                    entries.Add(construction);
                }
                constructionsByInterface[owner] = byInterface;
            }
            return byInterface.TryGetValue(interfaceId, out var matches) ? matches : Array.Empty<TypeBinding>();
        }

        internal bool Converts(TypeBinding from, TypeBinding to) =>
            ConvertsIdentity(DispatchIdentity(from), DispatchIdentity(to));

        // Internal dispatch inputs and their arguments are already identities.
        // Normalize only at the boundary, not at every specificity comparison.
        private bool ConvertsIdentity(TypeBinding from, TypeBinding to)
        {
            if (from.Equals(to))
                return true;
            if (from.IsOpen || to.IsOpen)
                return false;
            if (to.Head!.Type == MemberKind.Interface && NeoPrimitiveConformance.Kind(from) is not null)
                return PrimitiveConforms(from, to);
            if (TypeBindings.IsValueType(from.Head!) || TypeBindings.IsValueType(to.Head!))
                return false;
            if (from.Head!.Type == MemberKind.NSDelegate && to.Head!.Type == MemberKind.NSDelegate)
            {
                if ((from.Bindings?.Count ?? 0) != (to.Bindings?.Count ?? 0))
                    return false;
                foreach (var argument in from.Bindings!)
                {
                    if (!to.Bindings!.TryGetValue(argument.Key, out var target))
                        return false;
                    if (argument.Value.Equals(target))
                        continue;
                    if (!(argument.Key == "0" ? ConvertsIdentity(argument.Value, target) : ConvertsIdentity(target, argument.Value)))
                        return false;
                }
                return true;
            }
            if (from.Head!.Type is MemberKind.List or MemberKind.Set or MemberKind.Dictionary && to.Head!.Type == from.Head.Type)
                return CollectionConverts(from, to);
            if (to.Head!.Type == MemberKind.Object && to.Head.ObjectType is null)
                return true;
            if (to.Head.Type == MemberKind.Class && from.Head!.Type == MemberKind.Class)
                return NeoCollections.Includes(ClassChainIdentity(from), to);
            // IEnumerable and IEnumerator are covariant by contract, with or without their rows.
            if (to.Head.Type == MemberKind.Interface
                && SequenceElementKey(to.Head.InterfaceId) is { } key
                && SequenceElement(from, to.Head.InterfaceId!, key) is { } element)
            {
                if (to.Bindings?.TryGetValue(key, out var expected) == true
                    && ArgumentConvertsIdentity(NeoGenericParamVarianceKind.Out, element, expected))
                    return true;
                // A dictionary also enumerates its key-value pairs.
                if (from.Head!.Type != MemberKind.Dictionary)
                    return false;
            }
            if (to.Head.Type != MemberKind.Interface || from.Head!.Type is not
                (MemberKind.Class or MemberKind.Interface or MemberKind.List or MemberKind.Dictionary or MemberKind.Set))
                return false;
            foreach (var actual in Constructions(from, to.Head.InterfaceId!))
                if (InterfaceArgumentsConvert(actual, to))
                    return true;
            return false;
        }

        private bool InterfaceArgumentsConvert(TypeBinding actual, TypeBinding requested, string? relatedParameter = null)
        {
            var parameters = client.ProjectDataForRuntime.interfaces[requested.Head!.InterfaceId!].genericParams;
            if (parameters is null)
                return true;
            foreach (var parameter in parameters)
            {
                if (actual.Bindings?.TryGetValue(parameter.id, out var source) != true
                    || requested.Bindings?.TryGetValue(parameter.id, out var target) != true)
                    return false;
                // A nominal posting proves ancestry. Only a generic conversion target
                // still needs its closed arguments checked along the inheritance path.
                if (parameter.id == relatedParameter
                    && source!.Head?.Type is MemberKind.Class or MemberKind.Interface
                    && target!.Head?.Type is MemberKind.Class or MemberKind.Interface
                    && (parameter.variance == NeoGenericParamVarianceKind.In ? source : target).Bindings is not { Count: > 0 })
                    continue;
                if (!ArgumentConvertsIdentity(parameter.variance, source!, target!))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// P127 §4.8. A sequence element <paramref name="source"/> converts to
        /// <paramref name="target"/>. IEnumerable and IEnumerator are covariant
        /// by contract, with or without their interface rows.
        /// </summary>
        internal bool SequenceElementConverts(TypeBinding source, TypeBinding target) =>
            ArgumentConvertsIdentity(NeoGenericParamVarianceKind.Out, DispatchIdentity(source), DispatchIdentity(target));

        /// <summary>
        /// P127 §4.8. A List, Set or Dictionary converts to one of the same kind
        /// whose element its own converts to: identically, or by reference at any
        /// depth. A dictionary key never varies.
        /// </summary>
        private bool CollectionConverts(TypeBinding from, TypeBinding to)
        {
            int element = from.Head!.Type == MemberKind.Dictionary ? 1 : 0;
            if (element == 1 && !from.At(0).Equals(to.At(0)))
                return false;
            return ArgumentConvertsIdentity(NeoGenericParamVarianceKind.Out, from.At(element), to.At(element));
        }

        /// <summary>A held collection type converts to <paramref name="target"/>, as the compiler allows.</summary>
        internal bool HeldCollectionConverts(TypeBinding held, TypeBinding target) =>
            ConvertsIdentity(DispatchIdentity(held), DispatchIdentity(target));

        // Identity, or through the parameter's variance a reference
        // conversion, so a value type argument converts by identity only.
        private bool ArgumentConvertsIdentity(NeoGenericParamVarianceKind? variance, TypeBinding source, TypeBinding target)
        {
            if (source.Equals(target))
                return true;
            return variance switch
            {
                NeoGenericParamVarianceKind.Out => IsReference(source) && ConvertsIdentity(source, target),
                NeoGenericParamVarianceKind.In => IsReference(target) && ConvertsIdentity(target, source),
                _ => false,
            };
        }

        private static bool IsReference(TypeBinding type) =>
            type.Head is { } head && head.ClassId != NeoCollectionContract.KeyValuePair && !TypeBindings.IsValueType(head);

        private static string? SequenceElementKey(string? interfaceId) => interfaceId switch
        {
            NeoSequenceContract.Enumerable => NeoSequenceContract.EnumerableElement,
            NeoSequenceContract.Enumerator => NeoSequenceContract.EnumeratorElement,
            _ => null,
        };

        // The element a sequence yields: the same interface's argument, or for
        // IEnumerable a List, Set or Dictionary's entry (a dictionary's value).
        private static TypeBinding? SequenceElement(TypeBinding from, string interfaceId, string key)
        {
            if (from.Head!.Type == MemberKind.Interface && from.Head.InterfaceId == interfaceId)
                return from.Bindings?.TryGetValue(key, out var argument) == true ? argument : null;
            if (interfaceId != NeoSequenceContract.Enumerable)
                return null;
            return from.Head.Type switch
            {
                MemberKind.List or MemberKind.Set => from.At(0),
                MemberKind.Dictionary => from.At(1),
                _ => null,
            };
        }

        internal bool PrimitiveConforms(TypeBinding type, TypeBinding requested)
        {
            type = DispatchIdentity(type);
            requested = DispatchIdentity(requested);
            var key = (type, requested);
            if (primitiveConformance.TryGetValue(key, out bool cached))
                return cached;
            if (NeoPrimitiveConformance.Kind(type) is not { } kind)
                return primitiveConformance[key] = false;
            if (!type.Head!.Required && TypeBindings.IsValueType(type.Head))
                return primitiveConformance[key] = false;
            if (!NeoPrimitiveConformance.Implements(kind, requested.Head!.InterfaceId!))
                return primitiveConformance[key] = false;
            return primitiveConformance[key] = NeoCollections.Includes(Closure(type), requested);
        }

        internal (string Name, InterfaceMember Member) Declaration(TypeBinding construction, string memberId)
        {
            var key = (construction.Head!.InterfaceId!, memberId);
            if (declarations.TryGetValue(key, out var cached))
                return cached;
            if (indexedInterfaces.Add(key.Item1))
                foreach (var entry in client.ProjectDataForRuntime.interfaces[key.Item1].members)
                    declarations[(key.Item1, entry.Value.id ?? entry.Key)] = (NeoCallableSignature.Name(entry.Key), entry.Value);
            if (declarations.TryGetValue(key, out cached))
                return cached;
            throw new NSGetterRuntimeError($"Interface member '{memberId}' was not found.");
        }

        internal Implementation Resolve(TypeBinding receiver, TypeBinding requested, string memberId, string accessor, bool direct = false)
        {
            receiver = DispatchIdentity(receiver);
            requested = DispatchIdentity(requested);
            var key = (receiver, requested, memberId, accessor, direct);
            if (mappings.TryGetValue(key, out var cached))
            {
                if (cached.Ambiguity is string message)
                    throw new NeoAmbiguousImplementationError(message);
                return cached.Answer!;
            }
            try
            {
                var answer = ResolveUncached(receiver, requested, memberId, accessor, direct);
                mappings[key] = (answer, null);
                return answer;
            }
            catch (NeoAmbiguousImplementationError error)
            {
                mappings[key] = (null, error.Message);
                throw;
            }
        }

        private Implementation ResolveUncached(TypeBinding receiver, TypeBinding requested, string memberId, string accessor, bool direct)
        {
            var declaration = Declaration(requested, memberId);
            var contract = declaration.Member;
            if (NeoPrimitiveConformance.Kind(receiver) is { } primitiveKind)
            {
                if (!PrimitiveConforms(receiver, requested))
                    throw new NeoScriptPreExecutionValidationError($"Primitive '{NeoTypeNames.Of(receiver)}' has no intrinsic for interface member '{memberId}'.");
                string intrinsic = NeoPrimitiveIntrinsics.Resolve(primitiveKind, requested.Head!.InterfaceId!, declaration.Name);
                return intrinsic == "default" ? Body(contract, requested)
                    : new Implementation(memberId, primitiveMember: intrinsic, primitiveType: receiver);
            }
            if (direct || contract.Access == NeoMemberAccessKind.Private || contract.DeclaredModifier == NeoMemberModifierKind.Sealed
                || accessor == "get" && contract.GetterAccess == NeoMemberAccessKind.Private
                || accessor == "set" && contract.SetterAccess == NeoMemberAccessKind.Private)
                return Body(contract, requested);
            if (receiver.Head!.Type == MemberKind.Class)
            {
                var mapped = ListedImplementer(receiver, requested, memberId, declaration.Name, contract, accessor);
                if (mapped is not null)
                    return DispatchVirtual(receiver, mapped, accessor);
            }
            return DefaultImplementation(receiver, requested, memberId, declaration.Name, accessor);
        }

        // P127 §1.4's two default passes: exact constructed targets first; only
        // then variance, in the interface-map order added by each class level.
        private Implementation DefaultImplementation(TypeBinding receiver, TypeBinding requested, string memberId,
            string name, string accessor)
        {
            var entries = DefaultCandidates(receiver, memberId);
            // Exact defaults first, then variance whenever that pass
            // supplies no body. Holding an abstract exact slot is not a stop.
            for (int pass = 0; pass < 2; pass++)
            {
                bool exact = pass == 0;
                var candidates = new List<(TypeBinding Owner, InterfaceMember Member)>();
                List<DefaultCandidate> matches;
                if (exact)
                {
                    if (!entries.ByConstruction.TryGetValue(requested, out var direct))
                        continue;
                    matches = direct;
                }
                else
                {
                    matches = MatchingConstructions(entries, requested, entry => entry.Target);
                    matches.Sort((a, b) => a.Order.CompareTo(b.Order));
                }
                foreach (var entry in matches)
                {
                    if (entry.IsOverride && entry.Member.kind == NeoInterfaceMemberKind.Property
                        && !InterfaceHasAccessor(entry.Member, accessor))
                        continue;
                    candidates.Add((entry.Owner, entry.Member));
                }
                (TypeBinding Owner, InterfaceMember Member)? winner = null;
                if (exact)
                {
                    if (candidates.Count != 0)
                    {
                        // A universal winner survives the fold. Confirm it beats
                        // every rival, including holders of the same declaration:
                        // exactly 2(n - 1) constructed-specificity checks.
                        int best = 0;
                        for (int index = 1; index < candidates.Count; index++)
                            if (ConvertsIdentity(candidates[index].Owner, candidates[best].Owner))
                                best = index;
                        bool ambiguous = false;
                        for (int index = 0; index < candidates.Count; index++)
                            if (index != best && !ConvertsIdentity(candidates[best].Owner, candidates[index].Owner))
                                ambiguous = true;
                        if (ambiguous)
                            throw new NeoAmbiguousImplementationError($"Interface member '{name}' has competing implementations on '{NeoTypeNames.Of(receiver)}'.");
                        winner = candidates[best];
                    }
                }
                else
                {
                    // The first candidate slot never disappears. Only a
                    // more-specific holder of another declaration can replace it;
                    // later unrelated slots cannot affect the first slot's answer.
                    foreach (var candidate in candidates)
                        if (winner is null || candidate.Owner.Head!.InterfaceId != winner.Value.Owner.Head!.InterfaceId
                            && ConvertsIdentity(candidate.Owner, winner.Value.Owner))
                            winner = candidate;
                }
                if (winner is { } selected && selected.Member.implementationMemberId is not null
                    && selected.Member.DeclaredModifier != NeoMemberModifierKind.Abstract)
                    return Body(selected.Member, selected.Owner);
            }
            throw Missing(receiver, requested, name);
        }

        private readonly Dictionary<TypeBinding, Dictionary<string, ConstructionIndex<DefaultCandidate>>> defaultsByReceiver = new();

        private readonly struct DefaultCandidate
        {
            internal readonly TypeBinding Owner, Target;
            internal readonly InterfaceMember Member;
            internal readonly bool IsOverride;
            internal readonly int Order;
            internal DefaultCandidate(TypeBinding owner, TypeBinding target, InterfaceMember member, bool isOverride, int order)
            {
                Owner = owner;
                Target = target;
                Member = member;
                IsOverride = isOverride;
                Order = order;
            }
        }

        private ConstructionIndex<DefaultCandidate> DefaultCandidates(TypeBinding receiver, string memberId)
        {
            if (!defaultsByReceiver.TryGetValue(receiver, out var byMember))
            {
                byMember = new();
                int order = 0;
                void Add(string id, TypeBinding owner, TypeBinding target, InterfaceMember member, bool isOverride)
                {
                    if (!byMember.TryGetValue(id, out var entries))
                        byMember[id] = entries = new();
                    IndexConstruction(entries, target, new DefaultCandidate(owner, target, member, isOverride, order++));
                }
                // Retain the exact interface-map order from the shared listings.
                // A member is indexed under its own slot and, for an override,
                // under the slot it implements. No unrelated owner is revisited
                // by a subsequent distinct-slot query.
                foreach (var level in DefaultLevels(receiver))
                    foreach (var owner in level)
                    {
                        foreach (var entry in client.ProjectDataForRuntime.interfaces[owner.Head!.InterfaceId!].members)
                        {
                            var member = entry.Value;
                            if (member.implementationMemberId is not null)
                                Add(member.id ?? entry.Key, owner, owner, member, false);
                            if (member.explicitImplementation is { } site)
                                Add(site.interfaceMemberId, owner, Construct(site, owner), member, true);
                        }
                    }
                defaultsByReceiver[receiver] = byMember;
            }
            return byMember.TryGetValue(memberId, out var matches) ? matches : byMember[memberId] = new();
        }

        private IReadOnlyList<List<TypeBinding>> DefaultLevels(TypeBinding receiver)
        {
            if (receiver.Head!.Type == MemberKind.Interface)
                return new[] { new List<TypeBinding>(Closure(receiver)) };
            var index = ReceiverListings(receiver);
            var levels = new List<TypeBinding>[index.Levels.Count];
            for (int i = 0; i < levels.Length; i++)
                levels[i] = new();
            // A repeated construction belongs to its oldest class level, even
            // when a derived class lists it before a newly added construction.
            var seen = new HashSet<TypeBinding>();
            foreach (var entry in index.All)
                if (index.ByConstruction[entry.Closed][^1].Level == entry.Level && seen.Add(entry.Closed))
                    levels[entry.Level].Add(entry.Closed);
            return levels;
        }

        private static NeoMissingInterfaceImplementationError Missing(TypeBinding receiver, TypeBinding requested, string name) =>
            new($"'{NeoTypeNames.Of(receiver)}' has no implementation for '{NeoTypeNames.Of(requested)}.{name}'.");

        private static Implementation Body(InterfaceMember member, TypeBinding construction) =>
            member.implementationMemberId is string id
                ? new Implementation(id, member.IsStatic ? null : construction, member.IsStatic ? construction : null)
                : throw new NSGetterRuntimeError("The interface member has no implementation body.");

        private Dictionary<string, List<Member>> ExplicitSites(string classId)
        {
            if (explicitByClass.TryGetValue(classId, out var sites))
                return sites;
            sites = new();
            var functions = new Dictionary<string, List<Member>>();
            ownFunctionsByName[classId] = functions;
            var declaration = client.ProjectDataForRuntime.classes[classId];
            foreach (var key in NeoCollections.OrderedKeys(declaration.schemaKeyOrder, declaration.schema.Keys))
            {
                if (!declaration.schema.TryGetValue(key, out var id))
                    continue;
                var member = client.ProjectDataForRuntime.members[id];
                classSchemaKeys[member.id] = key;
                if (member is NSFunctionMember or FunctionMember && member.explicitImplementation is null)
                {
                    if (!functions.TryGetValue(member.name, out var overloads))
                        functions[member.name] = overloads = new();
                    overloads.Add(member);
                }
                if (member.explicitImplementation is not { } implementation)
                    continue;
                if (!sites.TryGetValue(implementation.interfaceMemberId, out var entries))
                    sites[implementation.interfaceMemberId] = entries = new();
                entries.Add(member);
            }
            return explicitByClass[classId] = sites;
        }

        private readonly Dictionary<(TypeBinding, string), Dictionary<TypeBinding, List<Member>>> explicitConstructions = new();

        private Implementation? Explicit(TypeBinding owner, TypeBinding requested, string memberId, string accessor, bool isStatic)
        {
            var key = (owner, memberId);
            if (!explicitConstructions.TryGetValue(key, out var constructions))
            {
                constructions = new();
                if (ExplicitSites(owner.Head!.ClassId!).TryGetValue(memberId, out var sites))
                    foreach (var member in sites)
                    {
                        AddListing(constructions, Construct(member.explicitImplementation!, owner), member);
                    }
                explicitConstructions[key] = constructions;
            }
            if (constructions.TryGetValue(requested, out var matches))
                foreach (var member in matches)
                {
                    if (HasAccessor(member, accessor))
                        return new Implementation(member.id, staticConstruction: isStatic ? owner : null);
                }
            return null;
        }

        private NeoInterfaceDispatch? declarationDispatch;
        private NeoInterfaceDispatch DeclarationDispatch => schemaValidation
            ? this : declarationDispatch ??= ForSchemaValidation(client);

        private sealed class ClassListings
        {
            internal readonly TypeBinding Owner;
            internal readonly List<TypeBinding> Listed;

            internal ClassListings(TypeBinding owner, List<TypeBinding> listed)
            {
                Owner = owner;
                Listed = listed;
            }
        }

        private readonly Dictionary<string, ClassListings> classListings = new();

        private ClassListings Listings(string classId)
        {
            if (classListings.TryGetValue(classId, out var cached))
                return cached;
            var declaration = client.ProjectDataForRuntime.classes[classId];
            var owner = TypeBindings.OpenClass(classId, declaration.genericParams);
            return classListings[classId] = new ClassListings(owner, Listed(owner));
        }

        private sealed class ListingEntry
        {
            internal readonly int Level;
            internal readonly int Order;
            internal readonly TypeBinding Symbolic;
            internal readonly TypeBinding Closed;
            internal ListingEntry(int level, int order, TypeBinding symbolic, TypeBinding closed)
            {
                Level = level;
                Order = order;
                Symbolic = symbolic;
                Closed = closed;
            }
        }

        private sealed class ArgumentListings<TEntry>
        {
            internal readonly Dictionary<TypeBinding, List<TEntry>> Exact = new();
            internal readonly Dictionary<string, List<TEntry>> Classes = new();
            internal readonly Dictionary<string, List<TEntry>> Interfaces = new();
            internal readonly List<TEntry> Other = new();
            internal Dictionary<(MemberKind Kind, string Id), List<(MemberKind Kind, string Id)>>? Relevant;
        }

        // Class listings and default bodies share the same exact/variance
        // postings. Consumers retain their own dispatch order after selection.
        private class ConstructionIndex<TEntry>
        {
            internal readonly Dictionary<TypeBinding, List<TEntry>> ByConstruction = new();
            internal readonly Dictionary<string, List<TEntry>> ByInterface = new();
            internal readonly Dictionary<(string, string), ArgumentListings<TEntry>> Arguments = new();
        }

        private sealed class ReceiverListingIndex : ConstructionIndex<ListingEntry>
        {
            internal readonly Dictionary<string, int> Levels = new();
            internal readonly List<ListingEntry> All = new();
        }

        private readonly Dictionary<TypeBinding, ReceiverListingIndex> receiverListings = new();

        private static void AddListing<TKey, TEntry>(Dictionary<TKey, List<TEntry>> index, TKey key, TEntry entry) where TKey : notnull
        {
            if (!index.TryGetValue(key, out var entries))
                index[key] = entries = new();
            entries.Add(entry);
        }

        private static void IndexConstruction<TEntry>(ConstructionIndex<TEntry> index, TypeBinding construction, TEntry entry)
        {
            AddListing(index.ByConstruction, construction, entry);
            string id = construction.Head!.InterfaceId!;
            AddListing(index.ByInterface, id, entry);
            foreach (var argument in construction.Bindings ?? new Dictionary<string, TypeBinding>())
            {
                if (!index.Arguments.TryGetValue((id, argument.Key), out var postings))
                    index.Arguments[(id, argument.Key)] = postings = new();
                AddListing(postings.Exact, argument.Value, entry);
                if (argument.Value.Head?.ClassId is string classId)
                    AddListing(postings.Classes, classId, entry);
                else if (argument.Value.Head?.InterfaceId is string interfaceId)
                    AddListing(postings.Interfaces, interfaceId, entry);
                else
                    postings.Other.Add(entry);
            }
        }

        // Both exact and variant dispatch use this index. Closing an own listing
        // is receiver work, never repeated for each requested construction.
        private ReceiverListingIndex ReceiverListings(TypeBinding receiver)
        {
            if (receiverListings.TryGetValue(receiver, out var cached))
                return cached;
            var index = new ReceiverListingIndex();
            var chain = ClassChain(receiver);
            for (int level = 0; level < chain.Count; level++)
            {
                var owner = chain[level];
                index.Levels.Add(owner.Head!.ClassId!, level);
                foreach (var symbolic in DeclarationDispatch.Listings(owner.Head.ClassId!).Listed)
                {
                    var construction = DeclaredConstruction(symbolic, owner);
                    var entry = new ListingEntry(level, index.All.Count, symbolic, construction);
                    index.All.Add(entry);
                    IndexConstruction(index, construction, entry);
                }
            }
            return receiverListings[receiver] = index;
        }

        private Dictionary<(MemberKind Kind, string Id), List<(MemberKind Kind, string Id)>>? declarationChildren;

        private IEnumerable<(MemberKind Kind, string Id)> DeclarationParents((MemberKind Kind, string Id) declaration)
        {
            if (declaration.Kind == MemberKind.Class)
            {
                var owner = client.ProjectDataForRuntime.classes[declaration.Id];
                if (owner.extendsClassId is string parent)
                    yield return (MemberKind.Class, parent);
                foreach (var implemented in owner.implementsInterfaces ?? new())
                    yield return (MemberKind.Interface, implemented.interfaceId);
            }
            else
                foreach (var parent in client.ProjectDataForRuntime.interfaces[declaration.Id].extendsInterfaces ?? new())
                    yield return (MemberKind.Interface, parent.interfaceId);
        }

        private Dictionary<(MemberKind Kind, string Id), List<(MemberKind Kind, string Id)>> DeclarationChildren()
        {
            if (declarationChildren is not null)
                return declarationChildren;
            declarationChildren = new();
            void AddParents((MemberKind Kind, string Id) child)
            {
                foreach (var parent in DeclarationParents(child))
                {
                    if (!declarationChildren.TryGetValue(parent, out var children))
                        declarationChildren[parent] = children = new();
                    children.Add(child);
                }
            }
            foreach (string id in client.ProjectDataForRuntime.classes.Keys)
                AddParents((MemberKind.Class, id));
            foreach (string id in client.ProjectDataForRuntime.interfaces.Keys)
                AddParents((MemberKind.Interface, id));
            return declarationChildren;
        }

        // Walk backwards from all postings once, retaining only direct edges
        // that a query can follow to a posting. Shared branches are visited once
        // during construction, rather than once for every cold request.
        private Dictionary<(MemberKind Kind, string Id), List<(MemberKind Kind, string Id)>> RelevantDeclarations<TEntry>(
            ArgumentListings<TEntry> postings, bool descendants)
        {
            if (postings.Relevant is not null)
                return postings.Relevant;
            var graph = new Dictionary<(MemberKind Kind, string Id), List<(MemberKind Kind, string Id)>>();
            var pending = new Stack<(MemberKind Kind, string Id)>();
            void Add((MemberKind Kind, string Id) declaration)
            {
                if (graph.TryAdd(declaration, new()))
                    pending.Push(declaration);
            }
            foreach (string id in postings.Classes.Keys)
                Add((MemberKind.Class, id));
            foreach (string id in postings.Interfaces.Keys)
                Add((MemberKind.Interface, id));
            var children = descendants ? null : DeclarationChildren();
            while (pending.Count != 0)
            {
                var current = pending.Pop();
                IEnumerable<(MemberKind Kind, string Id)> adjacent = descendants
                    ? DeclarationParents(current)
                    : children!.TryGetValue(current, out var entries) ? entries : Array.Empty<(MemberKind, string)>();
                foreach (var next in adjacent)
                {
                    Add(next);
                    graph[next].Add(current);
                }
            }
            return postings.Relevant = graph;
        }

        private IEnumerable<(MemberKind Kind, string Id)> RelatedDeclarations<TEntry>(
            ArgumentListings<TEntry> postings, (MemberKind Kind, string Id) declaration, bool descendants)
        {
            var graph = RelevantDeclarations(postings, descendants);
            if (!graph.ContainsKey(declaration))
                yield break;
            var pending = new Stack<(MemberKind Kind, string Id)>();
            var seen = new HashSet<(MemberKind Kind, string Id)>();
            pending.Push(declaration);
            while (pending.Count != 0)
            {
                var current = pending.Pop();
                if (!seen.Add(current))
                    continue;
                yield return current;
                foreach (var next in graph[current])
                {
                    pending.Push(next);
                }
            }
        }

        // Variant postings establish declaration ancestry. Constructed arguments
        // and mixed kinds still require a structural conversion check.
        private List<ListingEntry> MatchingListings(ReceiverListingIndex index, TypeBinding requested)
        {
            var matches = MatchingConstructions(index, requested, entry => entry.Closed);
            matches.Sort((left, right) =>
            {
                int level = left.Level.CompareTo(right.Level);
                if (level != 0)
                    return level;
                int exact = right.Closed.Equals(requested).CompareTo(left.Closed.Equals(requested));
                return exact != 0 ? exact : left.Order.CompareTo(right.Order);
            });
            return matches;
        }

        private List<TEntry> MatchingConstructions<TEntry>(ConstructionIndex<TEntry> index, TypeBinding requested,
            Func<TEntry, TypeBinding> construction)
        {
            string id = requested.Head!.InterfaceId!;
            if (!index.ByInterface.TryGetValue(id, out var all))
                return new();
            List<List<TEntry>>? selected = null;
            int count = all.Count;
            string? relatedParameter = null;
            foreach (var parameter in client.ProjectDataForRuntime.interfaces[id].genericParams ?? new())
            {
                var argument = requested.Bindings![parameter.id];
                var postings = index.Arguments[(id, parameter.id)];
                var buckets = new List<List<TEntry>>();
                if (parameter.variance is null || argument.IsOpen || TypeBindings.IsValueType(argument.Head!))
                {
                    if (postings.Exact.TryGetValue(argument, out var exact))
                        buckets.Add(exact);
                }
                else if (argument.Head!.Type is MemberKind.Class or MemberKind.Interface)
                {
                    var definition = (argument.Head.Type, argument.Head.ClassId ?? argument.Head.InterfaceId!);
                    foreach (var related in RelatedDeclarations(postings, definition, parameter.variance == NeoGenericParamVarianceKind.Out))
                    {
                        var byKind = related.Kind == MemberKind.Class ? postings.Classes : postings.Interfaces;
                        if (byKind.TryGetValue(related.Id, out var entries))
                            buckets.Add(entries);
                    }
                    buckets.Add(postings.Other);
                }
                else
                    continue;
                int size = 0;
                foreach (var bucket in buckets)
                    size += bucket.Count;
                if (size < count)
                {
                    relatedParameter = parameter.variance is not null && !argument.IsOpen
                        && argument.Head!.Type is MemberKind.Class or MemberKind.Interface ? parameter.id : null;
                    selected = buckets;
                    count = size;
                }
                if (count == 0)
                    break;
            }
            // Sequence conversion can also project a collection's element into
            // the interface, which the nominal argument posting does not prove.
            bool checkFullConversion = relatedParameter is null || SequenceElementKey(id) is not null;
            var matches = new List<TEntry>();
            if (selected is null)
                Collect(all);
            else
                foreach (var bucket in selected)
                    Collect(bucket);
            return matches;

            void Collect(List<TEntry> bucket)
            {
                foreach (var entry in bucket)
                {
                    var actual = construction(entry);
                    bool match = checkFullConversion
                        ? ConvertsIdentity(actual, requested)
                        : actual.Equals(requested) || (!actual.IsOpen && !requested.IsOpen
                            && InterfaceArgumentsConvert(actual, requested, relatedParameter));
                    if (match)
                        matches.Add(entry);
                }
            }
        }

        private sealed class MemberOwnerIndex
        {
            internal readonly List<string> Chain = new();
            internal readonly Dictionary<string, int> Levels = new();
            internal readonly Dictionary<string, List<int>> Explicit = new(), Named = new();
        }

        private readonly Dictionary<string, MemberOwnerIndex> memberOwners = new();

        private string? ParentMemberOwner(string classId, string memberId, string name) =>
            client.ProjectDataForRuntime.classes[classId].extendsClassId is string parent
                ? NearestMemberOwner(parent, memberId, name) : null;

        // Index the chain once for all slot/name queries, including absent
        // members. Ancestors share this index and query only their suffix.
        private string? NearestMemberOwner(string classId, string memberId, string name)
        {
            if (!schemaValidation)
                return DeclarationDispatch.NearestMemberOwner(classId, memberId, name);
            if (!memberOwners.TryGetValue(classId, out var index))
            {
                index = new();
                for (string? current = classId; current is not null; current = client.ProjectDataForRuntime.classes[current].extendsClassId)
                {
                    if (!index.Levels.TryAdd(current, index.Chain.Count))
                        throw new NSGetterRuntimeError($"Circular class extension detected at '{current}'.");
                    int level = index.Chain.Count;
                    index.Chain.Add(current);
                    foreach (string slot in ExplicitSites(current).Keys)
                        AddListing(index.Explicit, slot, level);
                    foreach (string key in NeoCollections.OrderedKeys(client.ProjectDataForRuntime.classes[current].schema.Keys, ownFunctionsByName[current].Keys))
                        AddListing(index.Named, key, level);
                }
                foreach (string owner in index.Chain)
                    memberOwners.TryAdd(owner, index);
            }
            int start = index.Levels[classId];
            int First(Dictionary<string, List<int>> postings, string key)
            {
                if (!postings.TryGetValue(key, out var levels))
                    return index.Chain.Count;
                int position = levels.BinarySearch(start);
                if (position < 0)
                    position = ~position;
                return position == levels.Count ? index.Chain.Count : levels[position];
            }
            int nearest = Math.Min(First(index.Explicit, memberId), First(index.Named, name));
            return nearest == index.Chain.Count ? null : index.Chain[nearest];
        }

        private static bool ClosedSignatureType(TypeBinding binding)
        {
            if (binding.Kind != TypeBindingKind.Closed)
                return false;
            if (binding.BindingMap is not null)
                foreach (var argument in binding.BindingMap.Values)
                    if (!ClosedSignatureType(argument))
                        return false;
            return true;
        }

        private static bool ClosedSignatureType(TypeInfo type) => ClosedSignatureType(NeoCallableSignature.TypeIdentity(type));

        private readonly Dictionary<(string ClassId, string AncestorId), TypeBinding> ancestorConstructions = new();

        // Compose a declaration-to-ancestor environment once, then substitute
        // each caller's arguments into it. Distinct interface requests share
        // both the member-placement search and this environment, including
        // generic and static members that cannot share a closed mapping.
        private TypeBinding AncestorConstruction(TypeBinding owner, string ancestorId)
        {
            if (!schemaValidation)
                return DeclarationDispatch.AncestorConstruction(owner, ancestorId);
            string classId = owner.Head!.ClassId!;
            if (classId == ancestorId)
                return owner;
            var key = (classId, ancestorId);
            if (!ancestorConstructions.TryGetValue(key, out var template))
            {
                var pending = new List<string>();
                var seen = new HashSet<string>();
                string current = classId;
                while (current != ancestorId && !ancestorConstructions.TryGetValue((current, ancestorId), out template))
                {
                    if (!seen.Add(current))
                        throw new NSGetterRuntimeError($"Circular class extension detected at '{current}'.");
                    pending.Add(current);
                    current = client.ProjectDataForRuntime.classes[current].extendsClassId
                        ?? throw new NSGetterRuntimeError($"'{ancestorId}' is not an ancestor of '{classId}'.");
                }
                if (current == ancestorId)
                    template = Listings(ancestorId).Owner;
                for (int index = pending.Count - 1; index >= 0; index--)
                {
                    string id = pending[index];
                    template = SchemaIdentity(Substitute(template!, BaseConstruction(Listings(id).Owner)!));
                    ancestorConstructions[(id, ancestorId)] = template;
                }
            }
            return SchemaIdentity(Substitute(template!, owner));
        }

        private sealed class ConstructionLister
        {
            internal readonly string ClassId;
            internal readonly ConstructionLister? Next;
            internal ConstructionLister(string classId, ConstructionLister? next)
            {
                ClassId = classId;
                Next = next;
            }
        }

        private readonly Dictionary<(TypeBinding Owner, TypeBinding Requested), ConstructionLister?> constructionQueries = new();
        private readonly Dictionary<(ConstructionLister, string, string), bool> possibleImplementations = new();

        private TypeBinding? BaseConstruction(TypeBinding owner)
        {
            var declaration = client.ProjectDataForRuntime.classes[owner.Head!.ClassId!];
            return declaration.extendsClassId is string parent
                ? TypeBinding.Closed(new TypeHead(MemberKind.Class, true, classId: parent),
                    SubstituteArguments(declaration.extendsGenericBindings, owner))
                : null;
        }

        // Alpha-normalize the whole query, not each argument separately: a base
        // bound as B<T,T> must remain distinct from B<T,U>. Parameter renames then
        // share suffix answers without retaining the calling descendant's names.
        private static (TypeBinding Owner, TypeBinding Requested) ConstructionQuery(TypeBinding owner, TypeBinding requested)
        {
            var parameters = new Dictionary<TypeBinding, TypeBinding>();
            TypeBinding Normalize(TypeBinding binding)
            {
                if (binding.IsOpen)
                {
                    if (!parameters.TryGetValue(binding, out var parameter))
                    {
                        parameter = TypeBinding.Open(new TypeDefinition(MemberKind.Class, classId: owner.Head!.ClassId!),
                            parameters.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        parameters.Add(binding, parameter);
                    }
                    return parameter;
                }
                if (binding.BindingMap is not { } bindings)
                    return TypeBinding.Closed(binding.Head!);
                var normalized = new Dictionary<string, TypeBinding>(bindings.Count);
                foreach (var key in NeoCollections.SortedKeys(bindings.Keys))
                    normalized.Add(key, Normalize(bindings[key]));
                return TypeBinding.Closed(binding.Head!, normalized);
            }
            return (Normalize(owner), Normalize(requested));
        }

        private readonly Dictionary<TypeBinding, HashSet<TypeBinding>> ownListingConstructions = new();

        private bool ListsConstruction(TypeBinding owner, TypeBinding requested)
        {
            if (!ownListingConstructions.TryGetValue(owner, out var listed))
            {
                listed = new();
                foreach (var construction in Listings(owner.Head!.ClassId!).Listed)
                {
                    listed.Add(SchemaIdentity(Substitute(construction, owner)));
                }
                ownListingConstructions[owner] = listed;
            }
            return listed.Contains(requested);
        }

        // Retain shared suffixes, never each class's inherited prefix. Alpha
        // normalization also shares a suffix across generic parameter renames.
        private ConstructionLister? InheritedListings(TypeBinding owner, TypeBinding requested)
        {
            var pending = new List<((TypeBinding Owner, TypeBinding Requested) Key, string? Lister)>();
            var seen = new HashSet<string>();
            ConstructionLister? result = null;
            for (var current = BaseConstruction(owner); current is not null; current = BaseConstruction(current))
            {
                var key = ConstructionQuery(current, requested);
                if (constructionQueries.TryGetValue(key, out result))
                    break;
                current = key.Owner;
                requested = key.Requested;
                string id = current.Head!.ClassId!;
                if (!seen.Add(id))
                    throw new NSGetterRuntimeError($"Circular class extension detected at '{id}'.");
                bool listed = ListsConstruction(current, requested);
                pending.Add((key, listed ? id : null));
            }
            for (int index = pending.Count - 1; index >= 0; index--)
            {
                var entry = pending[index];
                if (entry.Lister is not null)
                    result = new ConstructionLister(entry.Lister, result);
                constructionQueries[entry.Key] = result;
            }
            return result;
        }

        private readonly Dictionary<(string, string), ConstructionLister?> overrideOwners = new();

        private ConstructionLister? OverrideOwners(string memberId, string accessor)
        {
            var pending = new List<Member>();
            var seen = new HashSet<string>();
            ConstructionLister? result = null;
            for (string? current = memberId; current is not null && seen.Add(current);)
            {
                if (overrideOwners.TryGetValue((current, accessor), out result))
                    break;
                var member = client.ProjectDataForRuntime.members[current];
                pending.Add(member);
                current = member.extendsMemberId;
            }
            for (int index = pending.Count - 1; index >= 0; index--)
            {
                var member = pending[index];
                if (HasAccessor(member, accessor))
                    result = new ConstructionLister(client.SchemaOwnerClassId(member.id)!, result);
                overrideOwners[(member.id, accessor)] = result;
            }
            return result;
        }

        // The possible-implementation rule (P127 §5.4) is per accessor. A public
        // member between listers needs a new mapping; an override whose root
        // belongs to a lister (or precedes all listers) keeps the inherited slot.
        private bool KeepsBaseSlot(TypeBinding owner, TypeBinding requested, Implementation mapped,
            string accessor, bool isStatic, ReceiverListingIndex index)
        {
            var lister = InheritedListings(owner, requested);
            if (lister is null)
                return false;
            if (mapped.ImplicitMemberId is not string memberId)
                return true;
            int Level(string id) => index.Levels[client.SchemaOwnerClassId(id)!];
            if (isStatic)
                return index.Levels[lister.ClassId] <= Level(memberId);
            var key = (lister, memberId, accessor);
            if (possibleImplementations.TryGetValue(key, out bool known))
                return known;
            var passed = new List<ConstructionLister>();
            int memberLevel = Level(memberId);
            while (lister is not null)
            {
                if (possibleImplementations.TryGetValue((lister, memberId, accessor), out known))
                    break;
                passed.Add(lister);
                if (index.Levels[lister.ClassId] >= memberLevel)
                    break;
                lister = lister.Next;
            }
            if (lister is null || !possibleImplementations.ContainsKey((lister, memberId, accessor)))
            {
                known = false;
                for (var current = OverrideOwners(memberId, accessor); current is not null; current = current.Next)
                {
                    int level = index.Levels[current.ClassId];
                    while (lister is not null && index.Levels[lister.ClassId] < level)
                        lister = lister.Next;
                    if (lister is null || index.Levels[lister.ClassId] == level)
                    {
                        known = true;
                        break;
                    }
                }
            }
            foreach (var entry in passed)
                possibleImplementations[(entry, memberId, accessor)] = known;
            return known;
        }

        // One class walk for invariant and variant interfaces. At each level,
        // exact own listings precede variant own listings. An unchanged inherited
        // mapping belongs to its base level, so it cannot pre-empt a derived
        // variant member. Each listing is decided in its declaration's parameters.
        private Implementation? ListedImplementer(TypeBinding receiver, TypeBinding requested,
            string memberId, string name, InterfaceMember contract, string accessor)
        {
            var chain = ClassChain(receiver);
            var index = ReceiverListings(receiver);
            var declarations = DeclarationDispatch;
            using var entries = MatchingListings(index, requested).GetEnumerator();
            bool hasEntry = entries.MoveNext();
            string? memberOwner = NearestMemberOwner(receiver.Head!.ClassId!, memberId, name);
            while (hasEntry || memberOwner is not null)
            {
                int level = hasEntry ? entries.Current.Level : chain.Count;
                int memberLevel = memberOwner is null ? chain.Count : index.Levels[memberOwner];
                if (memberLevel < level)
                {
                    var explicitSite = Explicit(chain[memberLevel], requested, memberId, accessor, contract.IsStatic);
                    if (explicitSite is not null)
                        return explicitSite;
                    memberOwner = ParentMemberOwner(memberOwner!, memberId, name);
                    continue;
                }
                var entry = entries.Current;
                var ownerConstruction = chain[level];
                var listing = declarations.Listings(ownerConstruction.Head!.ClassId!);
                var construction = entry.Symbolic;
                var mapped = declarations.MapClass(listing.Owner, construction, memberId, name, contract, accessor);
                var matching = index.ByConstruction[entry.Closed];
                if (mapped is not null && client.SchemaOwnerClassId(mapped.ImplicitMemberId ?? mapped.MemberId) != listing.Owner.Head!.ClassId
                    && matching[^1].Level > level
                    && declarations.KeepsBaseSlot(listing.Owner, construction, mapped, accessor, contract.IsStatic, index))
                    mapped = null;
                if (mapped is not null)
                {
                    if (declarations.classSchemaKeys.TryGetValue(mapped.MemberId, out var schemaKey))
                        classSchemaKeys[mapped.MemberId] = schemaKey;
                    return new Implementation(mapped.MemberId,
                        staticConstruction: mapped.StaticConstruction is null ? null : SchemaIdentity(Substitute(mapped.StaticConstruction, ownerConstruction)));
                }
                hasEntry = entries.MoveNext();
                if (memberLevel == level && (!hasEntry || entries.Current.Level != level))
                    memberOwner = ParentMemberOwner(memberOwner!, memberId, name);
            }
            return null;
        }

        private Implementation? MapClass(TypeBinding owner, TypeBinding requested, string memberId, string name, InterfaceMember contract, string accessor)
        {
            var key = (owner, requested, memberId, accessor);
            if (classMappings.TryGetValue(key, out var cached))
                return cached;
            var searched = new List<TypeBinding>();
            Implementation? result = null;
            for (var id = NearestMemberOwner(owner.Head!.ClassId!, memberId, name); id is not null;
                id = ParentMemberOwner(id, memberId, name))
            {
                var current = AncestorConstruction(owner, id);
                if (classMappings.TryGetValue((current, requested, memberId, accessor), out result))
                    break;
                searched.Add(current);
                result = Explicit(current, requested, memberId, accessor, contract.IsStatic)
                    ?? Implicit(current, requested, name, contract, accessor);
                if (result is not null)
                    break;
            }
            // Cache the relevant declaration sites, including misses. Empty
            // ancestry is shared by memberOwners, not retained per request.
            foreach (var current in searched)
                classMappings[(current, requested, memberId, accessor)] = result;
            return classMappings[key] = result;
        }

        private Implementation? Implicit(TypeBinding owner, TypeBinding requested, string name, InterfaceMember contract, string accessor)
        {
            if (contract.kind == NeoInterfaceMemberKind.Function)
            {
                var matches = MatchingFunctions(owner, requested, name, contract, accessor);
                if (matches.Count == 0)
                    return null;
                var declaringOwner = owner;
                Member? chosen = LastVirtualRoot(matches);
                if (chosen is null)
                {
                    if (matches[0].extendsMemberId is null)
                        chosen = matches[0];
                    else
                    {
                        // An override reuses a slot. The nearest base with a matching
                        // virtual declaration supplies the slot, even if it is not this
                        // override's root; dispatch then follows that slot's own key.
                        var chain = ClassChain(owner);
                        for (int index = 1; index < chain.Count; index++)
                        {
                            chosen = LastVirtualRoot(MatchingFunctions(chain[index], requested, name, contract, accessor));
                            if (chosen is null)
                                continue;
                            declaringOwner = chain[index];
                            break;
                        }
                    }
                }
                // Valid overrides always have a root; retain the override like TS if none matches.
                chosen ??= matches[0];
                return new Implementation(chosen.id, staticConstruction: contract.IsStatic ? declaringOwner : null, implicitMemberId: matches[0].id);
            }
            if (!client.ProjectDataForRuntime.classes[owner.Head!.ClassId!].schema.TryGetValue(name, out var id))
                return null;
            var member = client.ProjectDataForRuntime.members[id];
            if (!Eligible(member, contract, accessor))
                return null;
            if (contract.kind == NeoInterfaceMemberKind.Property)
            {
                TypeInfo? actual = member is NSPropertyMember property
                    ? property.returnTypeInfo ?? NeoSchemaClassInheritance.WalkExtendsMemberChain(
                        property.id,
                        parent => client.ProjectDataForRuntime.members.GetValueOrDefault(parent),
                        ancestor => ancestor is NSPropertyMember inherited ? inherited.returnTypeInfo : null,
                        requireKind: MemberKind.NSProperty)
                    : NeoTypeRules.BindingTypeInfo(client, schemaValidation ? member : NeoGenericResolution.SubstituteMember(client, member, Environment(owner)));
                if (actual is null || !PropertyFits(actual, contract, owner, requested))
                    return null;
            }
            return new Implementation(member.id, staticConstruction: contract.IsStatic ? owner : null, implicitMemberId: member.id);
        }

        // Called only while filling a class mapping. The per-class name index retains
        // schemaKeyOrder followed by omitted keys; warm Resolve calls use mappings.
        private IReadOnlyList<Member> MatchingFunctions(TypeBinding owner, TypeBinding requested,
            string name, InterfaceMember contract, string accessor)
        {
            ExplicitSites(owner.Head!.ClassId!);
            if (!ownFunctionsByName[owner.Head.ClassId!].TryGetValue(name, out var overloads))
                return Array.Empty<Member>();
            var matches = new List<Member>();
            foreach (var candidate in overloads)
            {
                if (!Eligible(candidate, contract, accessor))
                    continue;
                var signature = Signature(candidate);
                var parameters = signature.Arguments;
                if ((signature.Generics?.Length ?? 0) != (contract.genericParams?.Length ?? 0)
                    || parameters.Length != contract.argumentTypes!.Count)
                    continue;
                bool matchesParameters = true;
                for (int index = 0; index < parameters.Length; index++)
                {
                    if (parameters[index].mode != contract.argumentTypes[index].mode
                        || !MatchesType(parameters[index], contract.argumentTypes[index], owner, requested))
                    {
                        matchesParameters = false;
                        break;
                    }
                }
                if (matchesParameters && MatchesType(signature.Result, contract.returnTypeInfo!, owner, requested))
                    matches.Add(candidate);
            }
            return matches;
        }

        private static Member? LastVirtualRoot(IReadOnlyList<Member> matches)
        {
            for (int index = matches.Count - 1; index >= 0; index--)
                if (matches[index].extendsMemberId is null
                    && matches[index].Modifier is NeoMemberModifierKind.Virtual or NeoMemberModifierKind.Abstract)
                    return matches[index];
            return null;
        }

        private readonly Dictionary<string, (FunctionArgumentTypeInfo[] Arguments, FunctionGenericParam[]? Generics, TypeInfo Result)> signatures = new();

        private (FunctionArgumentTypeInfo[] Arguments, FunctionGenericParam[]? Generics, TypeInfo Result) Signature(Member member)
        {
            if (signatures.TryGetValue(member.id, out var cached))
                return cached;
            var arguments = member is NSFunctionMember function ? function.argumentTypes : ((FunctionMember)member).argumentTypes;
            var generics = member is NSFunctionMember script ? script.genericParams : ((FunctionMember)member).genericParams;
            var result = member is NSFunctionMember method ? method.returnTypeInfo : ((FunctionMember)member).returnTypeInfo;
            if (member.extendsMemberId is string parent)
            {
                var inherited = Signature(client.ProjectDataForRuntime.members[parent]);
                arguments ??= inherited.Arguments;
                generics ??= inherited.Generics;
                result ??= inherited.Result;
            }
            return signatures[member.id] = (arguments, generics, result);
        }

        private static bool Eligible(Member member, InterfaceMember contract, string accessor) =>
            member.explicitImplementation is null && member.Access == NeoMemberAccessKind.Public
            && (member.Modifier == NeoMemberModifierKind.Static) == contract.IsStatic && HasAccessor(member, accessor)
            && (accessor != "get" || member.GetterAccess == NeoMemberAccessKind.Public)
            && (accessor != "set" || member.SetterAccess == NeoMemberAccessKind.Public
                && (member.DeclaredAccessors is NeoPropertyAccessorsKind.GetInit or NeoPropertyAccessorsKind.Init)
                    == (contract.Accessors is NeoPropertyAccessorsKind.GetInit or NeoPropertyAccessorsKind.Init));

        private bool MatchesType(TypeInfo actual, TypeInfo expected, TypeBinding owner, TypeBinding requested) =>
            Bound(actual, owner).Equals(Bound(expected, requested));

        /// <summary>
        /// P127 §5.4, the server's <c>implicitConstructionFits</c>: exactly when
        /// the interface writes the property, else by assignment.
        /// </summary>
        private bool PropertyFits(TypeInfo actual, InterfaceMember contract, TypeBinding owner, TypeBinding requested)
        {
            var from = Bound(actual, owner);
            var to = Bound(contract.typeInfo!, requested);
            return from.Equals(to) || !InterfaceHasAccessor(contract, "set") && ImplementationConverts(from, to, depth: 0);
        }

        /// <summary>
        /// The server's <c>isTypeInfoAssignable</c> under
        /// <c>TypeInfoConversions.Implementation</c>, erased, over symbolic
        /// identities: a reference reads through, a class converts along its
        /// chain and to the interfaces it constructs, <c>int</c> widens to
        /// <c>float</c>, and a class type parameter converts through its
        /// constraints. Nothing boxes.
        /// </summary>
        private bool ImplementationConverts(TypeBinding from, TypeBinding to, int depth)
        {
            if (from.Equals(to))
                return true;
            if (depth > MaxConversionDepth)
                return false;
            if (from.IsOpen)
            {
                if (from.Definition!.Type != MemberKind.Class)
                    return false;
                var parameter = client.ProjectDataForRuntime.classes[from.Definition.ClassId!].genericParams?.Find(declaration => declaration.id == from.Param);
                if (parameter?.constraints is not { } constraints)
                    return false;
                foreach (var constraint in constraints)
                    if (ImplementationConverts(SchemaIdentity(constraint.Binding(required: !from.Nullable)), to, depth + 1))
                        return true;
                return false;
            }
            if (from.Kind != TypeBindingKind.Closed)
                return false;
            // P112 §3.1: a reference reads through one layer at a time.
            if (from.Head!.Type == MemberKind.Reference)
                return ImplementationConverts(from.At(0), to, depth + 1);
            if (to.Kind != TypeBindingKind.Closed)
                return false;
            // Identities erase a reference type's `?`, so only a value type's `T?` refuses `T`, and `T` fits `T?`.
            if (!from.Head.Required && to.Head!.Required)
                return false;
            switch (from.Head.Type, to.Head!.Type)
            {
                case (MemberKind.Int, MemberKind.Float):
                    return true;
                case (MemberKind.Tuple, MemberKind.Tuple):
                    {
                        int count = from.Bindings?.Count ?? 0;
                        if (count != (to.Bindings?.Count ?? 0))
                            return false;
                        for (int index = 0; index < count; index++)
                        {
                            if (!ImplementationConverts(from.At(index), to.At(index), depth + 1))
                                return false;
                        }
                        return true;
                    }
                case (MemberKind.Class, MemberKind.Class):
                    return NeoCollections.Includes(ClassChainIdentity(from), to);
                case (MemberKind.Class or MemberKind.Interface, MemberKind.Interface):
                    return ConvertsIdentity(from, to);
                default:
                    return from.WithRequired(to.Head.Required).Equals(to);
            }
        }

        private const int MaxConversionDepth = 32;

        /// <summary>A member's declared type under the construction that owns it.</summary>
        private TypeBinding Bound(TypeInfo type, TypeBinding construction)
        {
            if (!schemaValidation)
                return NeoCallableSignature.TypeIdentity(NeoGenericResolution.SubstituteTypeInfo(client, type, Environment(construction)));
            var identity = NeoCallableSignature.TypeIdentity(type);
            if (ClosedSignatureType(identity))
                return SchemaIdentity(identity);
            var bindings = new Dictionary<string, TypeBinding>();
            var chain = construction.Head!.Type == MemberKind.Class ? ClassChain(construction) : Closure(construction);
            foreach (var entry in chain)
                foreach (var pair in entry.Bindings ?? new Dictionary<string, TypeBinding>())
                    bindings.TryAdd(pair.Key, pair.Value);
            return SchemaIdentity(Substitute(identity, TypeBinding.Closed(construction.Head, bindings)));
        }

        private static bool InterfaceHasAccessor(InterfaceMember member, string accessor) => accessor == "get"
            ? member.Accessors is NeoPropertyAccessorsKind.Get or NeoPropertyAccessorsKind.GetSet or NeoPropertyAccessorsKind.GetInit
            : member.Accessors is NeoPropertyAccessorsKind.Set or NeoPropertyAccessorsKind.GetSet or NeoPropertyAccessorsKind.GetInit or NeoPropertyAccessorsKind.Init;

        private readonly Dictionary<string, Member> storedMembers = new();

        // A bodied override changes dispatch; its nearest stored ancestor still owns the slot.
        internal Member StoredMember(Member member)
        {
            if (member is not NSPropertyMember || member.extendsMemberId is null)
                return member;
            if (storedMembers.TryGetValue(member.id, out var cached))
                return cached;
            var current = member;
            var seen = new HashSet<string>();
            while (current is NSPropertyMember && current.extendsMemberId is string parent && seen.Add(current.id)
                && client.ProjectDataForRuntime.members.TryGetValue(parent, out var inherited))
                current = inherited;
            return storedMembers[member.id] = current is NSPropertyMember or NSFunctionMember or FunctionMember ? member : current;
        }

        internal Member ClassAccessor(string? classId, string memberId, string accessor, bool direct = false)
        {
            var declared = client.ProjectDataForRuntime.members[memberId];
            if (direct || classId is null || declared.Access == NeoMemberAccessKind.Private
                || accessor == "get" && declared.GetterAccess == NeoMemberAccessKind.Private
                || accessor == "set" && declared.SetterAccess == NeoMemberAccessKind.Private)
                return DeclaredAccessor(memberId, accessor);
            var key = (classId, memberId, accessor);
            if (accessors.TryGetValue(key, out var cached))
                return cached;
            string? schemaKey = client.FindSchemaPlacement(memberId)?.schemaKey;
            string selected = schemaKey is null ? memberId : client.ResolveInstanceSurfaceMember(classId, schemaKey)?.memberId ?? memberId;
            return accessors[key] = DeclaredAccessor(selected, accessor);
        }

        // One signature per declaration and runtime class for the whole schema.
        // Short-lived method groups and stored listeners share the same targets.
        internal NSGetterEvaluator.DelegateTarget DelegateFunction(Member declaration, string? classId)
        {
            // A loop may create a fresh method group on each iteration.
            if (lastDelegateFunction is { } last && ReferenceEquals(last.declaration, declaration)
                && NSGetterEvaluator.SameId(last.receiverClassId, classId))
                return last;
            var key = (declaration.id, classId);
            if (delegateFunctions.TryGetValue(key, out var cached))
                return lastDelegateFunction = cached;
            string memberId = declaration.id;
            if (classId is not null)
            {
                var effective = ClassAccessor(classId, memberId, "call");
                if (effective is NSFunctionMember or FunctionMember)
                    memberId = effective.id;
            }
            return lastDelegateFunction = delegateFunctions[key] = new NSGetterEvaluator.DelegateTarget(client, declaration, classId, memberId);
        }

        private Member DeclaredAccessor(string memberId, string accessor)
        {
            var member = client.ProjectDataForRuntime.members[memberId];
            var visited = new HashSet<string>();
            while (!HasAccessor(member, accessor) && member.extendsMemberId is string parent && visited.Add(member.id))
                member = client.ProjectDataForRuntime.members[parent];
            return member;
        }

        // Loading materializes inherited setterCode on sparse overrides. That
        // body remains callable, but it does not declare a setter at this class.
        private static NeoPropertyAccessorsKind DeclaredPropertyAccessors(NSPropertyMember property) =>
            property.DeclaredAccessors ?? (property.DeclaresWireField("setterCode") && property.setterCode is not null
                ? NeoPropertyAccessorsKind.GetSet : NeoPropertyAccessorsKind.Get);

        // "set" selects a write body, including init during construction. Interface
        // eligibility separately requires the implementation's exact write-accessor kind.
        internal static bool HasAccessor(Member member, string accessor) => accessor switch
        {
            "call" => member is NSFunctionMember or FunctionMember,
            "get" => member is NSPropertyMember property ? DeclaredPropertyAccessors(property) is NeoPropertyAccessorsKind.Get or NeoPropertyAccessorsKind.GetSet or NeoPropertyAccessorsKind.GetInit : member is not NSFunctionMember and not FunctionMember,
            "set" => member is NSPropertyMember property ? DeclaredPropertyAccessors(property) is NeoPropertyAccessorsKind.Set or NeoPropertyAccessorsKind.GetSet or NeoPropertyAccessorsKind.GetInit or NeoPropertyAccessorsKind.Init : member.Mutability != NeoMemberMutabilityKind.ReadOnly || member.DeclaredAccessors == NeoPropertyAccessorsKind.GetInit,
            _ => false,
        };

        private Implementation DispatchVirtual(TypeBinding receiver, Implementation selected, string accessor)
        {
            var target = client.ProjectDataForRuntime.members[selected.MemberId];
            if (target.Modifier is not (NeoMemberModifierKind.Virtual or NeoMemberModifierKind.Abstract) && target.extendsMemberId is null)
                return selected;
            if (classSchemaKeys.TryGetValue(target.id, out var schemaKey)
                && client.ResolveInstanceSurfaceMember(receiver.Head!.ClassId!, schemaKey) is { } entry)
            {
                var implementation = DeclaredAccessor(entry.memberId, accessor);
                if (implementation.id == target.id || Extends(implementation, target.id))
                    return new Implementation(implementation.id);
            }
            return selected;
        }

        private bool Extends(Member member, string targetId)
        {
            while (member.extendsMemberId is string parent)
            {
                if (parent == targetId)
                    return true;
                member = client.ProjectDataForRuntime.members[parent];
            }
            return false;
        }
    }
}
