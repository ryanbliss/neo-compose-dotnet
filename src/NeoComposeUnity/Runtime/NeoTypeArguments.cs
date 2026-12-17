// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using UnityEngine;

namespace NeoCompose.Runtime
{
    /// <summary>One generated project's type IDs and lazily built reverse indexes.</summary>
    public sealed class NeoTypeCatalog
    {
        private static readonly IReadOnlyDictionary<Type, string> NoTypes = new Dictionary<Type, string>();
        internal static readonly NeoTypeCatalog Empty = new(NoTypes, null, NoTypes);
        private readonly IReadOnlyDictionary<Type, string> classes;
        private readonly IReadOnlyDictionary<Type, string> additional;
        internal readonly IReadOnlyDictionary<Type, string> Enums;
        internal readonly IReadOnlyDictionary<Type, string> Interfaces;
        private volatile Dictionary<string, Type>? readOnlyClasses;
        private volatile Dictionary<string, Type>? classesById;
        private volatile Dictionary<string, Type>? enumsById;
        private volatile Dictionary<string, Type>? interfacesById;

        /// <summary>The supplied maps must remain unchanged for the lifetime of the catalog.</summary>
        public NeoTypeCatalog(IReadOnlyDictionary<Type, string> classes,
            IReadOnlyDictionary<Type, string>? additionalClasses, IReadOnlyDictionary<Type, string> enums,
            IReadOnlyDictionary<Type, string>? interfaces = null)
        {
            this.classes = classes;
            additional = additionalClasses ?? NoTypes;
            Enums = enums;
            Interfaces = interfaces ?? NoTypes;
        }

        internal bool TryGetClassId(Type type, out string id) =>
            classes.TryGetValue(type, out id!) || additional.TryGetValue(type, out id!);

        internal bool TryGetEnumType(string id, out Type type) =>
            (enumsById ??= Index(Enums)).TryGetValue(id, out type!);

        internal bool TryGetInterfaceType(string id, out Type type) =>
            (interfacesById ??= Index(Interfaces)).TryGetValue(id, out type!);

        internal bool TryGetClassType(string id, out Type type) =>
            (classesById ??= Index(classes, additional)).TryGetValue(id, out type!);

        internal bool TryGetReadOnlyClassType(string id, out Type type)
        {
            if (readOnlyClasses is null)
            {
                var views = new Dictionary<string, Type>(StringComparer.Ordinal);
                foreach (var pair in additional)
                    if (pair.Key.IsInterface)
                        views[pair.Value] = pair.Key;
                foreach (var pair in classes)
                    if (pair.Key.IsInterface)
                        views[pair.Value] = pair.Key;
                readOnlyClasses = views;
            }
            return readOnlyClasses.TryGetValue(id, out type!);
        }

        private static Dictionary<string, Type> Index(IReadOnlyDictionary<Type, string> ids,
            IReadOnlyDictionary<Type, string>? extra = null)
        {
            var index = new Dictionary<string, Type>(ids.Count, StringComparer.Ordinal);
            Add(ids);
            if (extra is not null)
                Add(extra);
            return index;

            void Add(IReadOnlyDictionary<Type, string> entries)
            {
                foreach (var pair in entries)
                {
                    // Concrete classes win over read-only interfaces with the same ID.
                    if (!index.TryAdd(pair.Value, pair.Key) && !pair.Key.IsInterface)
                        index[pair.Value] = pair.Key;
                }
            }
        }
    }

    /// <summary>
    /// P110 §7.2. Maps a C# type argument to the NeoScript type a generic
    /// function binds. It only inspects <see cref="Type"/>, so it is AOT-safe.
    /// </summary>
    public sealed class NeoTypeArguments
    {
        private static readonly Dictionary<Type, MemberKind> PrimitiveKinds = new()
        {
            [typeof(bool)] = MemberKind.Bool,
            [typeof(int)] = MemberKind.Int,
            [typeof(float)] = MemberKind.Float,
            [typeof(decimal)] = MemberKind.Decimal,
            [typeof(string)] = MemberKind.String,
            [typeof(Sprite)] = MemberKind.Sprite,
            [typeof(AudioClip)] = MemberKind.Audio,
            [typeof(Vector2)] = MemberKind.Vector2,
            [typeof(Vector2Int)] = MemberKind.Vector2Int,
            [typeof(Vector3)] = MemberKind.Vector3,
            [typeof(Vector3Int)] = MemberKind.Vector3Int,
            [typeof(Color)] = MemberKind.Color,
        };

        private readonly Dictionary<Type, TypeInfo> cache = new();
        private readonly Dictionary<Type, TypeInfo[]> tables = new();
        private NeoTypeCatalog catalog = NeoTypeCatalog.Empty;

        internal int RegistrationRevision
        {
            get; private set;
        }
        private readonly NeoClient client;

        internal NeoTypeArguments(NeoClient client)
        {
            this.client = client;
        }

        /// <summary>
        /// Registers the generated project's class, enum and interface tables.
        /// A generic interface is keyed by its generic definition.
        /// </summary>
        public void Register(
            IReadOnlyDictionary<Type, string> classIds,
            IReadOnlyDictionary<Type, string> enumIds,
            IReadOnlyDictionary<Type, string>? interfaceIds = null)
        {
            Register(new NeoTypeCatalog(classIds, null, enumIds, interfaceIds));
        }

        /// <summary>Shares the generated project's immutable type maps across clients.</summary>
        public void Register(NeoTypeCatalog types)
        {
            catalog = types ?? throw new ArgumentNullException(nameof(types));
            RegistrationRevision++;
            cache.Clear();
            tables.Clear();
        }

        internal bool TryGetEnumType(string id, out Type type) => catalog.TryGetEnumType(id, out type);
        internal bool TryGetReadOnlyClassType(string id, out Type type) => catalog.TryGetReadOnlyClassType(id, out type!);
        internal bool TryGetClassType(string id, out Type type) => catalog.TryGetClassType(id, out type);
        internal bool TryGetInterfaceType(string id, out Type type) => catalog.TryGetInterfaceType(id, out type);

        /// <summary>The registered CLR enum or class type for <paramref name="type"/>'s id, as <see cref="Map"/> reads it.</summary>
        internal bool TryGetId(Type type, out MemberKind kind, out string id)
        {
            if (catalog.TryGetClassId(type, out id!))
            {
                kind = MemberKind.Class;
                return true;
            }
            if (catalog.Enums.TryGetValue(type, out id!))
            {
                kind = MemberKind.Enum;
                return true;
            }
            if (catalog.Interfaces.TryGetValue(type, out id!))
            {
                kind = MemberKind.Interface;
                return true;
            }
            kind = MemberKind.Unknown;
            id = "";
            return false;
        }

        /// <summary><typeparamref name="T"/>'s NeoScript type, cached per type.</summary>
        public TypeInfo Of<T>() => Of(typeof(T));

        /// <summary>
        /// A generic call's type-argument table, one entry per element of
        /// <typeparamref name="TTuple"/>, as in <c>Table&lt;(T, U)&gt;()</c>.
        /// Cached per tuple type, so a call allocates nothing and the
        /// runtime binds each table once.
        /// </summary>
        public TypeInfo[] Table<TTuple>()
            where TTuple : struct
        {
            Type tuple = typeof(TTuple);
            if (tables.TryGetValue(tuple, out TypeInfo[]? table))
                return table;
            var arguments = new List<TypeInfo>();
            AddTupleElements(tuple, arguments);
            table = arguments.ToArray();
            tables[tuple] = table;
            return table;
        }

        private void AddTupleElements(Type tuple, List<TypeInfo> arguments)
        {
            Type[] elements = tuple.GetGenericArguments();
            for (int i = 0; i < elements.Length; i++)
            {
                // A tuple of eight or more nests the rest in its eighth element.
                if (i == 7)
                    AddTupleElements(elements[i], arguments);
                else
                    arguments.Add(Of(elements[i]));
            }
        }

        private TypeInfo Of(Type type)
        {
            if (cache.TryGetValue(type, out TypeInfo? cached))
                return cached;
            TypeInfo typeInfo = Map(type);
            cache[type] = typeInfo;
            return typeInfo;
        }

        private TypeInfo Map(Type type)
        {
            if (catalog.TryGetClassId(type, out string? classId))
                return new ClassTypeInfo { type = MemberKind.Class, classId = classId, required = true };
            if (catalog.Enums.TryGetValue(type, out string? enumId))
                return new EnumTypeInfo { type = MemberKind.Enum, enumId = enumId, required = true };
            if (catalog.Interfaces.TryGetValue(type, out string? interfaceId))
                return new InterfaceTypeInfo { type = MemberKind.Interface, interfaceId = interfaceId, required = true };
            if (PrimitiveKinds.TryGetValue(type, out MemberKind kind))
                return new PrimitiveTypeInfo { type = kind, required = true };
            if (Nullable.GetUnderlyingType(type) is { } underlying)
            {
                TypeInfo nullable = Of(underlying).ShallowClone();
                nullable.required = false;
                return nullable;
            }
            if (type.IsGenericType)
            {
                Type definition = type.GetGenericTypeDefinition();
                Type[] arguments = type.GetGenericArguments();
                if (typeof(System.Runtime.CompilerServices.ITuple).IsAssignableFrom(type) && type.IsValueType)
                {
                    var types = new List<TypeInfo>();
                    AddTupleElements(type, types);
                    if (types.Count < 2)
                        throw new NeoTypeArgumentException("A NeoScript tuple requires at least two elements.");
                    var elements = new TupleElementTypeInfo[types.Count];
                    for (int i = 0; i < elements.Length; i++)
                        elements[i] = new TupleElementTypeInfo { typeInfo = types[i] };
                    return new TupleTypeInfo { type = MemberKind.Tuple, required = true, elements = elements };
                }
                if (definition == typeof(KeyValuePair<,>))
                    return NeoScript.NeoCollectionContract.Pair(new CollectionTypeInfo
                    {
                        type = MemberKind.Dictionary,
                        keyTypeInfo = Of(arguments[0]),
                        entryTypeInfo = Of(arguments[1])
                    });
                if (catalog.Interfaces.TryGetValue(definition, out string? genericInterfaceId))
                    return ConstructedInterface(type, genericInterfaceId, arguments);
                if (definition == typeof(IReadOnlyList<>))
                {
                    return new CollectionTypeInfo
                    {
                        type = MemberKind.List,
                        entryTypeInfo = Of(arguments[0]),
                        required = true,
                    };
                }
                if (definition == typeof(IReadOnlyDictionary<,>) && arguments[0] == typeof(string))
                {
                    return new CollectionTypeInfo
                    {
                        type = MemberKind.Dictionary,
                        entryTypeInfo = Of(arguments[1]),
                        required = true,
                    };
                }
            }
            if (NeoGeneratedTypesSupport.BindingOfClr(client, type) is { Kind: TypeBindingKind.Closed } binding)
                return NeoTypeBindings.ToTypeInfo(binding);
            throw new NeoTypeArgumentException(
                $"Type argument '{NeoDiagnostic.FullNameOf(type)}' has no NeoScript type.");
        }

        /// <summary>P113 §6. A constructed interface maps its C# arguments in its params' order.</summary>
        private TypeInfo ConstructedInterface(Type type, string interfaceId, Type[] arguments)
        {
            if (!client.TryGetInterface(interfaceId, out Interface? declaration))
            {
                throw new NeoTypeArgumentException(
                    $"Type argument '{NeoDiagnostic.FullNameOf(type)}' names interface '{interfaceId}', which the project doesn't declare.");
            }
            List<GenericParamDeclaration>? genericParams = declaration.genericParams;
            if (genericParams is null || genericParams.Count != arguments.Length)
            {
                throw new NeoTypeArgumentException(
                    $"Type argument '{NeoDiagnostic.FullNameOf(type)}' has {arguments.Length} arguments, and {declaration.name} takes {genericParams?.Count ?? 0}.");
            }
            var typeArguments = new Dictionary<string, TypeInfo>(arguments.Length);
            for (int i = 0; i < arguments.Length; i++)
                typeArguments[genericParams[i].id] = Of(arguments[i]);
            return new InterfaceTypeInfo
            {
                type = MemberKind.Interface,
                interfaceId = interfaceId,
                typeArguments = typeArguments,
                required = true,
            };
        }
    }
}
