// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;

namespace NeoCompose.Tests
{
    /// <summary>
    /// Copies a parsed export's whole object graph, compiled bodies included,
    /// so a test can edit its schema without parsing the export again. The
    /// copy shares only immutable objects and comparers with the original.
    /// </summary>
    internal sealed class NeoTestCopy
    {
        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static readonly Func<object, object> MemberwiseCopy = (Func<object, object>)typeof(object)
            .GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate(typeof(Func<object, object>));

        private static readonly Dictionary<Type, Func<object, NeoTestCopy, object>> Copiers = new();

        // One object reached twice stays one object in the copy.
        private readonly Dictionary<object, object> copies = new(ByReference.Instance);

        private NeoTestCopy()
        {
        }

        internal static T Of<T>(T source) where T : class => (T)new NeoTestCopy().Copy(source)!;

        private object? Copy(object? source)
        {
            if (source is null)
                return null;
            Type type = source.GetType();
            if (IsShared(type))
                return source;
            if (copies.TryGetValue(source, out object? copy))
                return copy;
            if (!Copiers.TryGetValue(type, out var copier))
                Copiers.Add(type, copier = CopierFor(type));
            return copier(source, this);
        }

        private static bool IsShared(Type type) =>
            type.IsPrimitive
            || type.IsEnum
            || type == typeof(string)
            || type == typeof(decimal)
            || typeof(MemberInfo).IsAssignableFrom(type)
            || typeof(Delegate).IsAssignableFrom(type)
            || typeof(IFormatProvider).IsAssignableFrom(type)
            || typeof(IEqualityComparer).IsAssignableFrom(type)
            || type.IsValueType && !HoldsReferences(type);

        private static bool HoldsReferences(Type type)
        {
            foreach (FieldInfo field in type.GetFields(Fields))
                if (!(field.FieldType.IsPrimitive || field.FieldType.IsEnum)
                    && (!field.FieldType.IsValueType || HoldsReferences(field.FieldType)))
                    return true;
            return false;
        }

        private static Func<object, NeoTestCopy, object> CopierFor(Type type)
        {
            if (typeof(JToken).IsAssignableFrom(type))
                return (source, _) => ((JToken)source).DeepClone();
            if (type.IsArray)
                return Generic(nameof(CopyArray), type.GetElementType()!);
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>))
                return Generic(nameof(CopyDictionary), type.GetGenericArguments());
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(HashSet<>))
                return Generic(nameof(CopyHashSet), type.GetGenericArguments());
            Action<object, NeoTestCopy> copyFields = FieldCopier(type);
            return (source, copies) =>
            {
                object copy = MemberwiseCopy(source);
                copies.copies.Add(source, copy);
                copyFields(copy, copies);
                return copy;
            };
        }

        private static Func<object, NeoTestCopy, object> Generic(string name, params Type[] arguments) =>
            (Func<object, NeoTestCopy, object>)typeof(NeoTestCopy)
                .GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(arguments)
                .CreateDelegate(typeof(Func<object, NeoTestCopy, object>));

        private static object CopyArray<T>(object source, NeoTestCopy copies)
        {
            var copy = (T[])((T[])source).Clone();
            copies.copies.Add(source, copy);
            if (!IsShared(typeof(T)))
                for (int index = 0; index < copy.Length; index++)
                    copy[index] = copies.CopyValue(copy[index]);
            return copy;
        }

        private static object CopyDictionary<TKey, TValue>(object source, NeoTestCopy copies) where TKey : notnull
        {
            var original = (Dictionary<TKey, TValue>)source;
            var copy = new Dictionary<TKey, TValue>(original.Count, original.Comparer);
            copies.copies.Add(source, copy);
            foreach (var entry in original)
                copy.Add(copies.CopyValue(entry.Key), copies.CopyValue(entry.Value));
            return copy;
        }

        private static object CopyHashSet<T>(object source, NeoTestCopy copies)
        {
            var original = (HashSet<T>)source;
            var copy = new HashSet<T>(original.Comparer);
            copies.copies.Add(source, copy);
            foreach (T entry in original)
                copy.Add(copies.CopyValue(entry));
            return copy;
        }

        private T CopyValue<T>(T value) => (T)Copy(value)!;

        /// <summary>
        /// Replaces each field that <paramref name="type"/> shares with its
        /// source by a copy. Emitted, because reflection writes are most of a
        /// copy's time and expressions can't assign a readonly field.
        /// </summary>
        private static Action<object, NeoTestCopy> FieldCopier(Type type)
        {
            MethodInfo copyValue = typeof(NeoTestCopy).GetMethod(nameof(CopyValue), BindingFlags.Instance | BindingFlags.NonPublic)!;
            var method = new DynamicMethod("Copy" + type.Name, typeof(void), new[] { typeof(object), typeof(NeoTestCopy) }, typeof(NeoTestCopy).Module, true);
            ILGenerator il = method.GetILGenerator();
            OpCode cast = type.IsValueType ? OpCodes.Unbox : OpCodes.Castclass;
            for (Type? declaring = type; declaring is not null && declaring != typeof(object); declaring = declaring.BaseType)
            {
                foreach (FieldInfo field in declaring.GetFields(Fields))
                {
                    if (IsShared(field.FieldType))
                        continue;
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(cast, type);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(cast, type);
                    il.Emit(OpCodes.Ldfld, field);
                    il.Emit(OpCodes.Call, copyValue.MakeGenericMethod(field.FieldType));
                    il.Emit(OpCodes.Stfld, field);
                }
            }
            il.Emit(OpCodes.Ret);
            return (Action<object, NeoTestCopy>)method.CreateDelegate(typeof(Action<object, NeoTestCopy>));
        }

        private sealed class ByReference : IEqualityComparer<object>
        {
            internal static readonly ByReference Instance = new();

            bool IEqualityComparer<object>.Equals(object left, object right) => ReferenceEquals(left, right);

            int IEqualityComparer<object>.GetHashCode(object value) => RuntimeHelpers.GetHashCode(value);
        }
    }
}
