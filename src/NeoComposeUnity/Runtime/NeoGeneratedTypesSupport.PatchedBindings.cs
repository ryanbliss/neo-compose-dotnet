// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Reflection;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    public static partial class NeoGeneratedTypesSupport
    {
        // A body-only patch can introduce a new construction without changing
        // the generated API. Only a miss reaches this path. Publish the result
        // to the same tables generated code populates at startup.
        private static ClassFactory BindConstruction(NeoClient client, Type definition,
            List<GenericParamDeclaration> parameters, TypeBinding key, TypeBinding? second)
        {
            try
            {
                Type? closed;
                if (parameters.Count is 1 or 2)
                {
                    var argument = WritableArgument(client, key);
                    if (argument is null)
                        closed = null;
                    else if (second is null)
                        closed = definition.MakeGenericType(argument);
                    else
                        closed = WritableArgument(client, second) is { } other ? definition.MakeGenericType(argument, other) : null;
                }
                else
                    closed = Construct(client, definition, key, parameters, WritableArgument);
                if (closed is null || FactoryFor(closed) is not { } factory)
                    throw new NeoTypeArgumentException(ProjectionError());
                constructions[(definition, key, second)] = factory;
                return factory;
            }
            catch (Exception error) when (IsBindingFailure(error))
            {
                throw new NeoTypeArgumentException(ProjectionError(), error);
            }

            string ProjectionError()
            {
                var arguments = NeoTypeNames.Of(key, client.ProjectDataForRuntime);
                if (second is not null)
                    arguments += ", " + NeoTypeNames.Of(second, client.ProjectDataForRuntime);
                return $"No generated projection for {definition} with binding {arguments}.";
            }
        }

        private static ClassFactory? FactoryFor(Type type)
        {
            if (registeredClasses.TryGetValue(type, out var factory))
                return factory;
            if (!type.IsConstructedGenericType || !typeof(NeoGeneratedClassValue).IsAssignableFrom(type))
                return null;

            // Every generated class declares Create, including abstract bases.
            // A miss here means a handwritten type or stripped code. Never
            // substitute an inherited factory that would construct the base.
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly;
            var create = type.GetMethod("Create", flags, null, new[] { typeof(NeoClient), typeof(NeoMemberClass) }, null);
            if (create is null)
                return null;
            var writable = type.GetMethod("CreateWritable", flags, null, new[] { typeof(NeoClient), typeof(NeoMemberClassWritable) }, null);
            factory = new ClassFactory(type, (ReadOnlyClassFactory)create.CreateDelegate(typeof(ReadOnlyClassFactory)),
                (WritableClassFactory?)writable?.CreateDelegate(typeof(WritableClassFactory)));
            registeredClasses[type] = factory;
            return factory;
        }

        private static Type? WritableArgument(NeoClient client, TypeBinding binding) =>
            ProjectArgument(client, binding, writable: true);

        // A simple argument needs neither the per-client CLR conversion cache
        // nor collection metadata. Leave those paths cold for primitive rows.
        private static Type? ProjectArgument(NeoClient client, TypeBinding binding, bool writable)
        {
            if (binding.Head is not { } head)
                return ClrTypeOf(client, binding);
            return head.Type switch
            {
                MemberKind.Int => head.Required ? typeof(int) : typeof(int?),
                MemberKind.Float => head.Required ? typeof(float) : typeof(float?),
                MemberKind.Bool => head.Required ? typeof(bool) : typeof(bool?),
                MemberKind.Decimal => head.Required ? typeof(decimal) : typeof(decimal?),
                MemberKind.String => typeof(string),
                _ => ProjectView(client, binding, head, writable),
            };
        }

        // Generic arguments use the SDK's live views. The CLR type of a script
        // value alone would give List<T> or Vector3 instead of NeoList<T> or NeoVector3.
        private static Type? ProjectView(NeoClient client, TypeBinding binding, TypeHead head, bool writable)
        {
            switch (head.Type)
            {
                case MemberKind.Class:
                    string id = head.ClassId!;
                    foreach (var declaration in client.ResolveClassInheritanceChain(id))
                    {
                        if (declaration.allowedStorage == NeoMemberStorage.Inherit)
                            continue;
                        writable = declaration.allowedStorage switch
                        {
                            NeoMemberStorage.Immutable => false,
                            NeoMemberStorage.Save or NeoMemberStorage.Session or NeoMemberStorage.Writable => true,
                            _ => writable,
                        };
                        break;
                    }
                    if (!writable && client.TypeArguments.TryGetReadOnlyClassType(id, out Type contract))
                        return Construct(client, contract, binding, ClassParameters(client, id), WritableArgument);
                    return client.TypeArguments.TryGetClassType(id, out Type definition)
                        ? Construct(client, definition, binding, ClassParameters(client, id), WritableArgument)
                        : null;
                case MemberKind.Reference:
                    var target = binding.At(0);
                    if (target.Head!.Type == MemberKind.Class && !NeoReferenceTypes.IsVariantClass(client, target.Head.ClassId!))
                        return ProjectArgument(client, target, false);
                    if (target.Head.Type == MemberKind.Set)
                        return ProjectArgument(client, target.At(0), false) is Type item
                            ? typeof(INeoReadOnlySet<>).MakeGenericType(item)
                            : null;
                    if (target.Head.Type is MemberKind.List or MemberKind.Dictionary)
                        return ProjectArgument(client, target, false);
                    return ClrTypeOf(client, binding);
                case MemberKind.Vector2:
                    return writable ? typeof(NeoVector2) : typeof(NeoReadOnlyVector2);
                case MemberKind.Vector2Int:
                    return writable ? typeof(NeoVector2Int) : typeof(NeoReadOnlyVector2Int);
                case MemberKind.Vector3:
                    return writable ? typeof(NeoVector3) : typeof(NeoReadOnlyVector3);
                case MemberKind.Vector3Int:
                    return writable ? typeof(NeoVector3Int) : typeof(NeoReadOnlyVector3Int);
                case MemberKind.Color:
                    return writable ? typeof(NeoColor) : typeof(NeoReadOnlyColor);
                case MemberKind.List:
                case MemberKind.Set:
                case MemberKind.Dictionary:
                    bool set = head.Type == MemberKind.Set;
                    var entry = binding.At(head.Type == MemberKind.Dictionary ? 1 : 0);
                    if (set && entry.Head?.Type == MemberKind.DialogueLookup)
                        return writable ? typeof(NeoDialogueReferenceSet) : typeof(NeoReadOnlyDialogueReferenceSet);
                    bool writableEntry = writable && (!set || entry.Head?.Type is MemberKind.Class or MemberKind.Interface);
                    if (ProjectArgument(client, entry, writableEntry) is not Type element)
                        return null;
                    // Only the wrapper type is needed to close the class. Its
                    // codec binds on the first actual collection read.
                    if (set)
                    {
                        Type setType = entry.Head?.Type switch
                        {
                            MemberKind.Reference => writable ? typeof(NeoLookupSet<>) : typeof(NeoReadOnlyLookupSet<>),
                            MemberKind.Enum => writable ? typeof(NeoEnumSet<>) : typeof(NeoReadOnlyEnumSet<>),
                            _ => writable ? typeof(NeoSet<>) : typeof(NeoReadOnlySet<>),
                        };
                        return setType.MakeGenericType(element);
                    }
                    if (head.Type == MemberKind.List)
                        return (writable ? typeof(NeoList<>) : typeof(NeoReadOnlyList<>)).MakeGenericType(element);
                    if (binding.At(0).Head?.Type == MemberKind.String)
                        return (writable ? typeof(NeoDictionary<>) : typeof(NeoReadOnlyDictionary<>)).MakeGenericType(element);
                    if (ClrTypeOf(client, binding.At(0)) is not Type key)
                        return null;
                    return (writable ? typeof(NeoDictionary<,>) : typeof(NeoReadOnlyDictionary<,>)).MakeGenericType(key, element);
                default:
                    return ClrTypeOf(client, binding);
            }
        }

        // Typed host calls may request a collection before any row or box
        // has introduced it. Match the same view families as RegisterList etc.
        internal static void BindCollection(Type type, bool lookup = false)
        {
            if (!type.IsConstructedGenericType)
                return;
            var definition = type.GetGenericTypeDefinition();
            var family = definition;
            if (lookup && family == typeof(INeoReadOnlySet<>))
                family = typeof(NeoLookupSet<>);
            else if (family == typeof(NeoReadOnlyList<>) || family == typeof(IReadOnlyList<>))
                family = typeof(NeoList<>);
            else if (family == typeof(NeoReadOnlySet<>) || family == typeof(INeoReadOnlySet<>))
                family = typeof(NeoSet<>);
            else if (family == typeof(NeoReadOnlyLookupSet<>))
                family = typeof(NeoLookupSet<>);
            else if (family == typeof(NeoReadOnlyDictionary<>))
                family = typeof(NeoDictionary<>);
            else if (family == typeof(NeoReadOnlyDictionary<,>) || family == typeof(IReadOnlyDictionary<,>))
                family = typeof(NeoDictionary<,>);
            if (family == typeof(NeoDictionary<,>))
            {
                var arguments = type.GetGenericArguments();
                if (definition == typeof(IReadOnlyDictionary<,>) && arguments[0] == typeof(string))
                    CollectionView(typeof(NeoDictionary<>), arguments[1], null, false);
                else
                    CollectionView(family, arguments[1], arguments[0], false);
            }
            else if (family == typeof(NeoList<>) || family == typeof(NeoSet<>) || family == typeof(NeoLookupSet<>)
                || family == typeof(NeoDictionary<>) || family == typeof(NeoReference<>))
                CollectionView(family, type.GetGenericArguments()[0], null, false);
        }

        private static BoxView? CollectionView(Type family, Type entry, Type? key, bool writable)
        {
            if (!boxViews.TryGetValue((family, entry, key), out var pair))
            {
                if (family == typeof(NeoEnumSet<>))
                    NeoEnumBindings.For(entry)?.BindBox();
                else if (key is not null)
                    CloseRegistration(NeoGenericBindings.RegisterDictionary<object, object>, key, entry);
                else if (family == typeof(NeoList<>))
                    CloseRegistration(NeoGenericBindings.RegisterList<object>, entry);
                else if (family == typeof(NeoSet<>))
                    CloseRegistration(NeoGenericBindings.RegisterSet<object>, entry);
                else if (family == typeof(NeoDictionary<>))
                    CloseRegistration(NeoGenericBindings.RegisterDictionary<object>, entry);
                else if (family == typeof(NeoReference<>))
                    CloseRegistration(NeoGenericBindings.RegisterReference<object>, entry);
                else if (family == typeof(NeoLookupSet<>))
                {
                    if (entry.IsConstructedGenericType && entry.GetGenericTypeDefinition() == typeof(NeoReference<>))
                        CloseRegistration(NeoGenericBindings.RegisterReference<object>, entry.GetGenericArguments());
                    else
                        CloseRegistration(NeoGenericBindings.RegisterLookupSet<object>, entry);
                }
                if (!boxViews.TryGetValue((family, entry, key), out pair))
                    return null;
            }
            return writable ? pair.Writable : pair.ReadOnly;
        }

        // Close a statically referenced SDK method once. All subsequent calls,
        // including boxed reads, use its ordinary strongly typed delegates.
        private static void CloseRegistration(Action registration, params Type[] arguments)
        {
            try
            {
                var closed = registration.Method.GetGenericMethodDefinition().MakeGenericMethod(arguments);
                ((Action)closed.CreateDelegate(typeof(Action)))();
            }
            catch (Exception error) when (IsBindingFailure(error))
            {
                throw new NeoTypeArgumentException($"Cannot bind {registration.Method} for {string.Join<Type>(", ", arguments)}.", error);
            }
        }

        private static bool IsBindingFailure(Exception error) =>
            error is ArgumentException or TypeLoadException or MissingMethodException or NotSupportedException;

        private static Func<NeoMemberDelegate, NeoClient, Delegate> BindPatchedDelegate(Type type)
        {
            var arguments = type.GetGenericArguments();
            CloseRegistration(RegisterDelegateBinder<Delegate, object>, type, arguments[0]);
            return delegateBinders[type];
        }

        private static void RegisterDelegateBinder<TDelegate, TResult>() where TDelegate : Delegate
        {
            var arguments = typeof(TDelegate).GetGenericArguments();
            foreach (var method in typeof(NeoMemberDelegate).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
            {
                if (method.Name != nameof(NeoMemberDelegate.Bind) || method.GetGenericArguments().Length != arguments.Length)
                    continue;
                var bind = method.MakeGenericMethod(arguments);
                RegisterDelegate<TDelegate, TResult>((Func<NeoMemberDelegate, Func<object?, TResult>, TDelegate>)
                    bind.CreateDelegate(typeof(Func<NeoMemberDelegate, Func<object?, TResult>, TDelegate>)));
                return;
            }
            throw new NotSupportedException($"Unsupported NeoDelegate arity {arguments.Length}.");
        }
    }
}
