// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using UnityEngine;
using Member = NeoCompose.Runtime.Json.Member;

namespace NeoCompose.Runtime
{
    // Collection-valued dictionary keys use the read-only interface family.
    // Its reader can share the concrete wrapper's codec without widening writes.
    internal interface INeoBindingReader<out T>
    {
        T Read(NeoMember node);
    }

    /// <summary>
    /// Read/write codec for one generic-typed member
    /// (specs/class-generics.md Decision 12 / §9). Resolved lazily
    /// per instance from the node's substituted member record via
    /// <see cref="NeoGenericBindings.Resolve{T}(NeoClient, NeoMember)"/>
    /// and cached in a private field by generated code — no constructor
    /// threading.
    /// </summary>
    public sealed class NeoGenericBinding<T> : INeoBindingReader<T>
    {
        private readonly Func<NeoMember, T> read;
        private readonly Action<NeoMember, T> write;
        private readonly Func<T, NeoValueWritePayload?> serialize;

        internal NeoGenericBinding(
            MemberKind kind,
            Func<NeoMember, T> read,
            Action<NeoMember, T> write,
            Func<T, NeoValueWritePayload?> serialize)
        {
            Kind = kind;
            this.read = read;
            this.write = write;
            this.serialize = serialize;
        }

        /// <summary>The substituted runtime member kind this codec projects.</summary>
        public MemberKind Kind
        {
            get;
        }

        /// <summary>Reads the member's current value off the child node.</summary>
        public T Read(NeoMember node) => read(node);

        /// <summary>
        /// Writes <paramref name="value"/> through the child node's writable
        /// surface. Optional collection fields can be replaced or cleared.
        /// Required collections mutate through the wrapper <see cref="Read"/> returns.
        /// </summary>
        public void Write(NeoMember node, T value) => write(node, value);

        /// <summary>
        /// Serializes <paramref name="value"/> to the write payload the
        /// saved collection wrappers expect — the <c>serializeItem</c>
        /// delegate body for a <see cref="NeoList{T}"/> /
        /// <see cref="NeoDictionary{T}"/> whose entry type is generic
        /// (codegen resolves this codec from the STAMPED collection node,
        /// because a new entry has no child node to resolve against).
        /// </summary>
        public NeoValueWritePayload? Serialize(T value) => serialize(value);
    }

    /// <summary>
    /// Resolves <see cref="NeoGenericBinding{T}"/> codecs from substituted
    /// member records (specs/class-generics.md §9). This is the
    /// runtime half of the cross-repo contract documented above
    /// <c>resolveGenericScopeForEmission</c> in the web codegen
    /// (<c>generate-unity-classes.ts</c>) — the emitted call surface is:
    ///
    /// <code>
    /// private NeoGenericBinding&lt;T&gt;? _speedGenericBinding;
    /// public T Speed
    /// {
    ///     get
    ///     {
    ///         var child = node.Get&lt;NeoMember&gt;("Speed");
    ///         _speedGenericBinding ??= NeoGenericBindings.Resolve&lt;T&gt;(client, child);
    ///         return _speedGenericBinding.Read(child);
    ///     }
    ///     set
    ///     {
    ///         var child = writableNode.Get&lt;NeoMember&gt;("Speed");
    ///         _speedGenericBinding ??= NeoGenericBindings.Resolve&lt;T&gt;(client, child);
    ///         _speedGenericBinding.Write(child, value);
    ///     }
    /// }
    /// </code>
    ///
    /// <para>Saved collection wrappers with a generic ENTRY additionally
    /// resolve an entry codec from the stamped collection node for their
    /// serializer hook:
    /// <c>item =&gt; NeoGenericBindings.Resolve&lt;TEntry&gt;(client, collectionNode).Serialize(item)</c>
    /// — when the passed node is a collection node and <c>T</c> is not that
    /// collection's own wrapper projection, resolution targets the node's
    /// (stamp-substituted) entry member.</para>
    ///
    /// <para><b>Accepted projections per substituted runtime kind</b> (the
    /// same C# types <c>csharpValueType</c> emits; kinds marked (†) accept
    /// the nullable form too — a non-nullable value-type read throws when
    /// no value is stored):</para>
    /// <list type="bullet">
    ///   <item><description>Bool → <c>bool</c> (†)</description></item>
    ///   <item><description>Int → <c>int</c> (†)</description></item>
    ///   <item><description>Float → <c>double</c> (†)</description></item>
    ///   <item><description>Decimal → <c>decimal</c> (†)</description></item>
    ///   <item><description>String → <c>string</c> (localized strings read
    ///   resolved text)</description></item>
    ///   <item><description>Color → <c>NeoReadOnlyColor</c> /
    ///   <c>NeoColor</c> (bound wrappers; unset optional reads null), or the
    ///   native <c>Color</c> (†)</description></item>
    ///   <item><description>Vector2/2Int/3/3Int → the matching
    ///   <c>NeoReadOnlyVector*</c> / <c>NeoVector*</c> wrapper, or the
    ///   native <c>Vector*</c> (†)</description></item>
    ///   <item><description>Sprite → <c>Sprite</c>; Audio →
    ///   <c>AudioClip</c></description></item>
    ///   <item><description>Enum (single-select) → the generated enum
    ///   (converted through the registered options; nullable
    ///   when the member is optional) or raw <c>string</c> option
    ///   id</description></item>
    ///   <item><description>Enum (multiSelect) →
    ///   <c>IReadOnlyList&lt;Enum&gt;</c> or raw
    ///   <c>string[]</c></description></item>
    ///   <item><description>Tuple → the corresponding ValueTuple, including
    ///   nullable tuples and snapshot collection elements. Whole-slot writes
    ///   use the ordinary tuple serializer and parent write path.</description></item>
    ///   <item><description>Class → the generated class; dispatched through
    ///   the class's generated <c>Create</c>/<c>CreateWritable</c> factory
    ///   (registered by the project), matching the registry+checked-cast
    ///   semantics constructed-Class slots use</description></item>
    ///   <item><description>Object → the slot's CLR type (<c>object</c>,
    ///   <c>ValueType</c>, <c>Enum</c>, <c>Type</c>, <c>CultureInfo</c> or
    ///   <c>NumberFormatInfo</c>); values read and write as an
    ///   <c>object</c> field does (P127 §1.3)</description></item>
    ///   <item><description>List → <c>NeoReadOnlyList&lt;TEntry&gt;</c> /
    ///   <c>NeoList&lt;TEntry&gt;</c>; Dictionary →
    ///   <c>NeoReadOnlyDictionary&lt;TEntry&gt;</c> /
    ///   <c>NeoDictionary&lt;TEntry&gt;</c>; Set → <c>NeoReadOnlySet&lt;TEntry&gt;</c> /
    ///   <c>NeoSet&lt;TEntry&gt;</c>; multi-select Enum →
    ///   <c>NeoReadOnlyEnumSet&lt;TEnum&gt;</c> / <c>NeoEnumSet&lt;TEnum&gt;</c>.
    ///   Mutate entries through the wrapper. Optional fields also accept
    ///   whole-value assignment via <see cref="NeoGenericBinding{T}.Write"/>.
    ///   The project registers closed codecs at startup.</description></item>
    /// </list>
    ///
    /// <para>A <c>T</c>/runtime-kind mismatch throws a descriptive error
    /// naming the member, the substituted kind's expected projection,
    /// and the actual generic argument.</para>
    /// </summary>
    public static class NeoGenericBindings
    {
        /// <summary>
        /// Resolves the codec for <paramref name="node"/>. For scalar slots
        /// the node's own (already substituted) member record decides the
        /// kind; for a collection node whose own wrapper projection does not
        /// match <typeparamref name="T"/>, resolution targets the node's
        /// stamp-substituted ENTRY member (the saved-wrapper serializer
        /// hook shape).
        /// </summary>
        public static NeoGenericBinding<T> Resolve<T>(NeoClient client, NeoMember node)
        {
            if (node is null)
            {
                throw new ArgumentNullException(
                    nameof(node),
                    "NeoGenericBindings.Resolve requires the member's child node.");
            }
            if (node is NeoMemberList listNode
                && !TargetsOwnCollectionWrapper<T>(listNode.EntryMember, isList: true))
            {
                return ResolveForMember<T>(client, listNode.EntryMember, listNode);
            }
            if (node is NeoMemberDictionary dictionaryNode
                && !TargetsOwnCollectionWrapper<T>(dictionaryNode.EntryMember, isList: false))
            {
                return ResolveForMember<T>(client, dictionaryNode.EntryMember, dictionaryNode);
            }
            return ResolveForMember<T>(client, node.member, node is NeoMemberTuple ? node : null);
        }

        /// <summary>
        /// True when <typeparamref name="T"/> should be treated as the
        /// collection node's OWN wrapper projection rather than an entry
        /// projection: it is the matching wrapper shape AND the entry is not
        /// itself a collection (a nested-collection entry's projection is
        /// also a wrapper — the entry codec wins there, matching the
        /// serializer-hook emission).
        /// </summary>
        private static bool TargetsOwnCollectionWrapper<T>(Member entryMember, bool isList)
        {
            if (entryMember is ListMember or DictionaryMember)
                return false;
            if (HasWrapper<T>(isList))
                return true;
            Factories<T>.EnsureWrapper();
            return HasWrapper<T>(isList);
        }

        private static bool HasWrapper<T>(bool isList) => isList
            ? Factories<T>.List is not null || Factories<T>.Set is not null
            : Factories<T>.Dictionary is not null || Factories<T>.KeyedDictionary is not null;

        /// <summary>
        /// Record-based core — resolves a codec from a substituted member
        /// record directly (used for collection entry codecs, where the
        /// entry member is known before any entry node exists).
        /// </summary>
        /// <param name="collection">The collection an entry codec serializes new entries into.</param>
        internal static NeoGenericBinding<T> ResolveForMember<T>(
            NeoClient client,
            Member member,
            NeoMember? collection = null)
        {
            var codec = CreateCodec<T>(client, member, collection);
            if (member.Requirement == NeoMemberRequirementKind.Required ||
                member is not (ListMember or DictionaryMember
                    or EnumMember { Selection: NeoMemberSelectionKind.Multi }
                    or LookupMember { Selection: NeoMemberSelectionKind.Multi }
                    or DialogueLookupMember { Selection: NeoMemberSelectionKind.Multi }))
                return codec;

            // Match generated getters even when T is closed at runtime. A null
            // row and an allocated collection with zero entries are distinct.
            return new NeoGenericBinding<T>(
                member.kind,
                node => node.value is ArrayMemberValue { value: not null } or ObjectMemberValue { value: not null }
                    ? codec.Read(node) : default!,
                (node, value) => AssignClassThroughParent(node, member,
                    NeoGeneratedTypesSupport.CollectionValue(client, node, value)),
                codec.Serialize);
        }

        private static NeoGenericBinding<T> CreateCodec<T>(NeoClient client, Member member, NeoMember? collection)
        {
            switch (member.kind)
            {
                case MemberKind.Bool:
                    return BoolCodec<T>(member);
                case MemberKind.Int:
                    return IntCodec<T>(member);
                case MemberKind.Float:
                    return FloatCodec<T>(member);
                case MemberKind.Decimal:
                    return DecimalCodec<T>(member);
                case MemberKind.String:
                    return StringCodec<T>(member);
                case MemberKind.Color:
                    return ColorCodec<T>(member);
                case MemberKind.Vector2:
                    return Vector2Codec<T>(member);
                case MemberKind.Vector2Int:
                    return Vector2IntCodec<T>(member);
                case MemberKind.Vector3:
                    return Vector3Codec<T>(member);
                case MemberKind.Vector3Int:
                    return Vector3IntCodec<T>(member);
                case MemberKind.Sprite:
                    return SpriteCodec<T>(client, member);
                case MemberKind.Audio:
                    return AudioCodec<T>(client, member);
                case MemberKind.Enum:
                    return EnumCodec<T>(client, member);
                case MemberKind.Class:
                    return ClassCodec<T>(client, member);
                case MemberKind.List:
                    if (Factories<T>.List is null)
                        Factories<T>.EnsureWrapper();
                    return RegisteredCodec<T>(client, member, Factories<T>.List);
                case MemberKind.Set:
                    if (Factories<T>.Set is null)
                        Factories<T>.EnsureWrapper();
                    return RegisteredCodec<T>(client, member, Factories<T>.Set);
                case MemberKind.Dictionary:
                    if (!HasWrapper<T>(false))
                        Factories<T>.EnsureWrapper();
                    var factory = member is DictionaryMember { KeyKind: NeoDictionaryKeyKind.String }
                        ? Factories<T>.Dictionary
                        : Factories<T>.KeyedDictionary;
                    return RegisteredCodec<T>(client, member, factory);
                case MemberKind.Tuple:
                    return TupleCodec<T>(client, member, collection);
                case MemberKind.Lookup:
                    return LookupCodec<T>(client, member, collection);
                case MemberKind.DialogueLookup:
                    return DialogueLookupCodec<T>(client, member);
                case MemberKind.Object:
                    return ObjectCodec<T>(client, member, collection);
                case MemberKind.Generic:
                    throw new InvalidOperationException(
                        $"NeoGenericBindings.Resolve received the un-substituted Generic slot '{member.name}' ({member.id}) — substitution must run before codec resolution (is the node's parent a Class node with a closed class context?).");
                default:
                    throw new InvalidOperationException(
                        $"NeoGenericBindings.Resolve: runtime kind {member.kind} of member '{member.name}' ({member.id}) is not an eligible generic binding kind (spec Decision 14).");
            }
        }

        // ------------------------------------------------------------------
        // Shared helpers.
        // ------------------------------------------------------------------

        private static InvalidOperationException Mismatch<T>(
            Member member,
            string expectedProjection)
        {
            return new InvalidOperationException(
                $"Generic binding mismatch on member '{member.name}' ({member.id}): the substituted runtime kind {member.kind} projects '{expectedProjection}', but the generic argument is '{NeoDiagnostic.FullNameOf(typeof(T))}'. For host-supplied collections, register the projection with NeoGenericBindings before use.");
        }

        private static InvalidOperationException MissingValue<T>(Member member)
        {
            return new InvalidOperationException(
                $"Generic member '{member.name}' ({member.id}) has no stored value, but the generic argument '{NeoDiagnostic.FullNameOf(typeof(T))}' is non-nullable.");
        }

        private static TNode RequireNode<TNode>(NeoMember node, Member member)
            where TNode : NeoMember
        {
            if (node is TNode match)
                return match;
            throw new InvalidOperationException(
                $"Generic member '{member.name}' ({member.id}) resolved a {NeoDiagnostic.NameOf(node)} node where a {NeoDiagnostic.NameOf(typeof(TNode))} was expected — the node was constructed from a different substitution than this codec.");
        }

        private static TNode RequireWritable<TNode>(NeoMember node, Member member)
            where TNode : NeoMember
        {
            if (node is TNode match)
                return match;
            throw new InvalidOperationException(
                $"Cannot write generic member '{member.name}' ({member.id}): the node is the read-only {NeoDiagnostic.NameOf(node)}; writes require the {NeoDiagnostic.NameOf(typeof(TNode))} constructed under Save/Session ownership.");
        }

        private static NeoGenericBinding<T> Adapt<T, TActual>(NeoGenericBinding<TActual> codec)
        {
            // Callers verify typeof(T) == typeof(TActual) before adapting,
            // so the double cast is an identity conversion.
            return (NeoGenericBinding<T>)(object)codec;
        }

        // ------------------------------------------------------------------
        // Scalar codecs.
        // ------------------------------------------------------------------

        private static NeoGenericBinding<T> BoolCodec<T>(Member member)
        {
            if (typeof(T) == typeof(bool?))
            {
                return Adapt<T, bool?>(new NeoGenericBinding<bool?>(
                    MemberKind.Bool,
                    node => RequireNode<NeoMemberBool>(node, member).value?.value,
                    (node, v) => RequireWritable<NeoMemberBoolWritable>(node, member).Set(v),
                    v => NeoValueWritePayload.FromValue(v)));
            }
            if (typeof(T) == typeof(bool))
            {
                return Adapt<T, bool>(new NeoGenericBinding<bool>(
                    MemberKind.Bool,
                    node => RequireNode<NeoMemberBool>(node, member).value?.value
                        ?? throw MissingValue<T>(member),
                    (node, v) => RequireWritable<NeoMemberBoolWritable>(node, member).Set(v),
                    v => NeoValueWritePayload.FromValue(v)));
            }
            throw Mismatch<T>(member, "bool' or 'bool?");
        }

        private static NeoGenericBinding<T> IntCodec<T>(Member member)
        {
            if (typeof(T) == typeof(int?))
            {
                return Adapt<T, int?>(new NeoGenericBinding<int?>(
                    MemberKind.Int,
                    node => ReadInt(node, member),
                    (node, v) => RequireWritable<NeoMemberIntWritable>(node, member).Set(v),
                    v => NeoValueWritePayload.FromValue(v.HasValue ? (double?)v.Value : null)));
            }
            if (typeof(T) == typeof(int))
            {
                return Adapt<T, int>(new NeoGenericBinding<int>(
                    MemberKind.Int,
                    node => ReadInt(node, member) ?? throw MissingValue<T>(member),
                    (node, v) => RequireWritable<NeoMemberIntWritable>(node, member).Set(v),
                    v => NeoValueWritePayload.FromValue((double)v)));
            }
            throw Mismatch<T>(member, "int' or 'int?");
        }

        private static int? ReadInt(NeoMember node, Member member)
        {
            var raw = RequireNode<NeoMemberInt>(node, member).value?.value;
            return raw.HasValue ? (int)raw.Value : null;
        }

        private static NeoGenericBinding<T> FloatCodec<T>(Member member)
        {
            // Payloads stay double, the evaluator's number type; a float
            // widens exactly.
            if (typeof(T) == typeof(float?))
            {
                return Adapt<T, float?>(new NeoGenericBinding<float?>(
                    MemberKind.Float,
                    node => ReadFloat(node, member),
                    (node, v) => RequireWritable<NeoMemberFloatWritable>(node, member).Set(v),
                    v => NeoValueWritePayload.FromValue(v.HasValue ? (double?)v.Value : null)));
            }
            if (typeof(T) == typeof(float))
            {
                return Adapt<T, float>(new NeoGenericBinding<float>(
                    MemberKind.Float,
                    node => ReadFloat(node, member) ?? throw MissingValue<T>(member),
                    (node, v) => RequireWritable<NeoMemberFloatWritable>(node, member).Set(v),
                    v => NeoValueWritePayload.FromValue((double)v)));
            }
            throw Mismatch<T>(member, "float' or 'float?");
        }

        private static float? ReadFloat(NeoMember node, Member member)
        {
            var raw = RequireNode<NeoMemberFloat>(node, member).value?.value;
            return raw.HasValue ? (float)raw.Value : null;
        }

        private static NeoGenericBinding<T> DecimalCodec<T>(Member member)
        {
            if (typeof(T) == typeof(decimal?))
            {
                return Adapt<T, decimal?>(new NeoGenericBinding<decimal?>(
                    MemberKind.Decimal,
                    node => NeoDecimalValues.ParseOrNull(
                        RequireNode<NeoMemberDecimal>(node, member).value?.value),
                    (node, v) => RequireWritable<NeoMemberDecimalWritable>(node, member).Set(v),
                    v => NeoValueWritePayload.FromValue(NeoDecimalValues.FormatOrNull(v))));
            }
            if (typeof(T) == typeof(decimal))
            {
                return Adapt<T, decimal>(new NeoGenericBinding<decimal>(
                    MemberKind.Decimal,
                    node => NeoDecimalValues.ParseOrNull(
                        RequireNode<NeoMemberDecimal>(node, member).value?.value)
                        ?? throw MissingValue<T>(member),
                    (node, v) => RequireWritable<NeoMemberDecimalWritable>(node, member).Set(v),
                    v => NeoValueWritePayload.FromValue(NeoDecimalValues.Format(v))));
            }
            throw Mismatch<T>(member, "decimal' or 'decimal?");
        }

        private static NeoGenericBinding<T> StringCodec<T>(Member member)
        {
            if (typeof(T) != typeof(string))
            {
                throw Mismatch<T>(member, "string");
            }
            bool localized = member is StringMember stringMember
                && stringMember.Format == NeoStringFormatKind.Localized;
            return Adapt<T, string?>(new NeoGenericBinding<string?>(
                MemberKind.String,
                node =>
                {
                    var stringNode = RequireNode<NeoMemberString>(node, member);
                    string? text = localized ? stringNode.Text : stringNode.value?.value;
                    if (text is null && member.Requirement == NeoMemberRequirementKind.Required)
                    {
                        throw new InvalidOperationException(
                            $"Required string '{member.name}' ({member.id}) has no value.");
                    }
                    return text;
                },
                (node, v) => RequireWritable<NeoMemberStringWritable>(node, member).Set(v),
                v => NeoValueWritePayload.FromValue(v)));
        }

        // ------------------------------------------------------------------
        // Color codec — codegen projects the bound wrapper family
        // (NeoReadOnlyColor read-only / NeoColor saved); the native Color
        // forms are additionally accepted for hand-written call sites.
        // ------------------------------------------------------------------

        private static NeoGenericBinding<T> ColorCodec<T>(Member member)
        {
            if (typeof(T) == typeof(NeoColor))
            {
                return Adapt<T, NeoColor?>(new NeoGenericBinding<NeoColor?>(
                    MemberKind.Color,
                    node =>
                    {
                        var colorNode = RequireNode<NeoMemberColor>(node, member);
                        return colorNode.value?.value is null ? null : new NeoColor(colorNode);
                    },
                    (node, v) => RequireWritable<NeoMemberColorWritable>(node, member)
                        .Set(v is null ? (Color?)null : v.Value),
                    v => NeoValueWritePayload.FromValue(
                        v is null ? null : NeoGeneratedTypesSupport.ColorValue(v.Value))));
            }
            if (typeof(T) == typeof(NeoReadOnlyColor))
            {
                return Adapt<T, NeoReadOnlyColor?>(new NeoGenericBinding<NeoReadOnlyColor?>(
                    MemberKind.Color,
                    node =>
                    {
                        var colorNode = RequireNode<NeoMemberColor>(node, member);
                        return colorNode.value?.value is null ? null : new NeoReadOnlyColor(colorNode);
                    },
                    (node, v) => RequireWritable<NeoMemberColorWritable>(node, member)
                        .Set(v is null ? (Color?)null : v.Value),
                    v => NeoValueWritePayload.FromValue(
                        v is null ? null : NeoGeneratedTypesSupport.ColorValue(v.Value))));
            }
            if (typeof(T) == typeof(Color?))
            {
                return Adapt<T, Color?>(new NeoGenericBinding<Color?>(
                    MemberKind.Color,
                    node => ReadColor(node, member),
                    (node, v) => RequireWritable<NeoMemberColorWritable>(node, member).Set(v),
                    v => NeoValueWritePayload.FromValue(
                        v.HasValue ? NeoGeneratedTypesSupport.ColorValue(v.Value) : null)));
            }
            if (typeof(T) == typeof(Color))
            {
                return Adapt<T, Color>(new NeoGenericBinding<Color>(
                    MemberKind.Color,
                    node => ReadColor(node, member) ?? throw MissingValue<T>(member),
                    (node, v) => RequireWritable<NeoMemberColorWritable>(node, member).Set(v),
                    v => NeoValueWritePayload.FromValue(NeoGeneratedTypesSupport.ColorValue(v))));
            }
            throw Mismatch<T>(member, "NeoReadOnlyColor', 'NeoColor', 'Color' or 'Color?");
        }

        private static Color? ReadColor(NeoMember node, Member member)
        {
            var raw = RequireNode<NeoMemberColor>(node, member).value?.value;
            return raw is null ? null : NeoGeneratedTypesSupport.ReadColorValue(raw);
        }

        // ------------------------------------------------------------------
        // Vector codecs — same wrapper-family projection as Color.
        // ------------------------------------------------------------------

        private static NeoGenericBinding<T> Vector2Codec<T>(Member member)
        {
            if (typeof(T) == typeof(NeoVector2))
            {
                return Adapt<T, NeoVector2?>(new NeoGenericBinding<NeoVector2?>(
                    MemberKind.Vector2,
                    node =>
                    {
                        var vectorNode = RequireNode<NeoMemberVector2>(node, member);
                        return vectorNode.value?.value is null ? null : new NeoVector2(vectorNode);
                    },
                    (node, v) => RequireWritable<NeoMemberVector2Writable>(node, member)
                        .Set(v is null ? (Vector2?)null : v.Value),
                    v => NeoValueWritePayload.FromValue(
                        v is null ? null : NeoGeneratedTypesSupport.Vector2Value(v.Value))));
            }
            if (typeof(T) == typeof(NeoReadOnlyVector2))
            {
                return Adapt<T, NeoReadOnlyVector2?>(new NeoGenericBinding<NeoReadOnlyVector2?>(
                    MemberKind.Vector2,
                    node =>
                    {
                        var vectorNode = RequireNode<NeoMemberVector2>(node, member);
                        return vectorNode.value?.value is null
                            ? null
                            : new NeoReadOnlyVector2(vectorNode);
                    },
                    (node, v) => RequireWritable<NeoMemberVector2Writable>(node, member)
                        .Set(v is null ? (Vector2?)null : v.Value),
                    v => NeoValueWritePayload.FromValue(
                        v is null ? null : NeoGeneratedTypesSupport.Vector2Value(v.Value))));
            }
            if (typeof(T) == typeof(Vector2?))
            {
                return Adapt<T, Vector2?>(new NeoGenericBinding<Vector2?>(
                    MemberKind.Vector2,
                    node => ReadVector2(node, member),
                    (node, v) => RequireWritable<NeoMemberVector2Writable>(node, member).Set(v),
                    v => NeoValueWritePayload.FromValue(
                        v.HasValue ? NeoGeneratedTypesSupport.Vector2Value(v.Value) : null)));
            }
            if (typeof(T) == typeof(Vector2))
            {
                return Adapt<T, Vector2>(new NeoGenericBinding<Vector2>(
                    MemberKind.Vector2,
                    node => ReadVector2(node, member) ?? throw MissingValue<T>(member),
                    (node, v) => RequireWritable<NeoMemberVector2Writable>(node, member).Set(v),
                    v => NeoValueWritePayload.FromValue(NeoGeneratedTypesSupport.Vector2Value(v))));
            }
            throw Mismatch<T>(
                member,
                "NeoReadOnlyVector2', 'NeoVector2', 'Vector2' or 'Vector2?");
        }

        private static Vector2? ReadVector2(NeoMember node, Member member)
        {
            var raw = RequireNode<NeoMemberVector2>(node, member).value?.value;
            return raw is null ? null : NeoGeneratedTypesSupport.ReadVector2Value(raw);
        }

        private static NeoGenericBinding<T> Vector2IntCodec<T>(Member member)
        {
            if (typeof(T) == typeof(NeoVector2Int))
            {
                return Adapt<T, NeoVector2Int?>(new NeoGenericBinding<NeoVector2Int?>(
                    MemberKind.Vector2Int,
                    node =>
                    {
                        var vectorNode = RequireNode<NeoMemberVector2Int>(node, member);
                        return vectorNode.value?.value is null ? null : new NeoVector2Int(vectorNode);
                    },
                    (node, v) => RequireWritable<NeoMemberVector2IntWritable>(node, member)
                        .Set(v is null ? (Vector2Int?)null : v.Value),
                    v => NeoValueWritePayload.FromValue(
                        v is null ? null : NeoGeneratedTypesSupport.Vector2IntValue(v.Value))));
            }
            if (typeof(T) == typeof(NeoReadOnlyVector2Int))
            {
                return Adapt<T, NeoReadOnlyVector2Int?>(new NeoGenericBinding<NeoReadOnlyVector2Int?>(
                    MemberKind.Vector2Int,
                    node =>
                    {
                        var vectorNode = RequireNode<NeoMemberVector2Int>(node, member);
                        return vectorNode.value?.value is null
                            ? null
                            : new NeoReadOnlyVector2Int(vectorNode);
                    },
                    (node, v) => RequireWritable<NeoMemberVector2IntWritable>(node, member)
                        .Set(v is null ? (Vector2Int?)null : v.Value),
                    v => NeoValueWritePayload.FromValue(
                        v is null ? null : NeoGeneratedTypesSupport.Vector2IntValue(v.Value))));
            }
            if (typeof(T) == typeof(Vector2Int?))
            {
                return Adapt<T, Vector2Int?>(new NeoGenericBinding<Vector2Int?>(
                    MemberKind.Vector2Int,
                    node => ReadVector2Int(node, member),
                    (node, v) => RequireWritable<NeoMemberVector2IntWritable>(node, member).Set(v),
                    v => NeoValueWritePayload.FromValue(
                        v.HasValue ? NeoGeneratedTypesSupport.Vector2IntValue(v.Value) : null)));
            }
            if (typeof(T) == typeof(Vector2Int))
            {
                return Adapt<T, Vector2Int>(new NeoGenericBinding<Vector2Int>(
                    MemberKind.Vector2Int,
                    node => ReadVector2Int(node, member) ?? throw MissingValue<T>(member),
                    (node, v) => RequireWritable<NeoMemberVector2IntWritable>(node, member).Set(v),
                    v => NeoValueWritePayload.FromValue(NeoGeneratedTypesSupport.Vector2IntValue(v))));
            }
            throw Mismatch<T>(
                member,
                "NeoReadOnlyVector2Int', 'NeoVector2Int', 'Vector2Int' or 'Vector2Int?");
        }

        private static Vector2Int? ReadVector2Int(NeoMember node, Member member)
        {
            var raw = RequireNode<NeoMemberVector2Int>(node, member).value?.value;
            return raw is null ? null : NeoGeneratedTypesSupport.ReadVector2IntValue(raw);
        }

        private static NeoGenericBinding<T> Vector3Codec<T>(Member member)
        {
            if (typeof(T) == typeof(NeoVector3))
            {
                return Adapt<T, NeoVector3?>(new NeoGenericBinding<NeoVector3?>(
                    MemberKind.Vector3,
                    node =>
                    {
                        var vectorNode = RequireNode<NeoMemberVector3>(node, member);
                        return vectorNode.value?.value is null ? null : new NeoVector3(vectorNode);
                    },
                    (node, v) => RequireWritable<NeoMemberVector3Writable>(node, member)
                        .Set(v is null ? (Vector3?)null : v.Value),
                    v => NeoValueWritePayload.FromValue(
                        v is null ? null : NeoGeneratedTypesSupport.Vector3Value(v.Value))));
            }
            if (typeof(T) == typeof(NeoReadOnlyVector3))
            {
                return Adapt<T, NeoReadOnlyVector3?>(new NeoGenericBinding<NeoReadOnlyVector3?>(
                    MemberKind.Vector3,
                    node =>
                    {
                        var vectorNode = RequireNode<NeoMemberVector3>(node, member);
                        return vectorNode.value?.value is null
                            ? null
                            : new NeoReadOnlyVector3(vectorNode);
                    },
                    (node, v) => RequireWritable<NeoMemberVector3Writable>(node, member)
                        .Set(v is null ? (Vector3?)null : v.Value),
                    v => NeoValueWritePayload.FromValue(
                        v is null ? null : NeoGeneratedTypesSupport.Vector3Value(v.Value))));
            }
            if (typeof(T) == typeof(Vector3?))
            {
                return Adapt<T, Vector3?>(new NeoGenericBinding<Vector3?>(
                    MemberKind.Vector3,
                    node => ReadVector3(node, member),
                    (node, v) => RequireWritable<NeoMemberVector3Writable>(node, member).Set(v),
                    v => NeoValueWritePayload.FromValue(
                        v.HasValue ? NeoGeneratedTypesSupport.Vector3Value(v.Value) : null)));
            }
            if (typeof(T) == typeof(Vector3))
            {
                return Adapt<T, Vector3>(new NeoGenericBinding<Vector3>(
                    MemberKind.Vector3,
                    node => ReadVector3(node, member) ?? throw MissingValue<T>(member),
                    (node, v) => RequireWritable<NeoMemberVector3Writable>(node, member).Set(v),
                    v => NeoValueWritePayload.FromValue(NeoGeneratedTypesSupport.Vector3Value(v))));
            }
            throw Mismatch<T>(
                member,
                "NeoReadOnlyVector3', 'NeoVector3', 'Vector3' or 'Vector3?");
        }

        private static Vector3? ReadVector3(NeoMember node, Member member)
        {
            var raw = RequireNode<NeoMemberVector3>(node, member).value?.value;
            return raw is null ? null : NeoGeneratedTypesSupport.ReadVector3Value(raw);
        }

        private static NeoGenericBinding<T> Vector3IntCodec<T>(Member member)
        {
            if (typeof(T) == typeof(NeoVector3Int))
            {
                return Adapt<T, NeoVector3Int?>(new NeoGenericBinding<NeoVector3Int?>(
                    MemberKind.Vector3Int,
                    node =>
                    {
                        var vectorNode = RequireNode<NeoMemberVector3Int>(node, member);
                        return vectorNode.value?.value is null ? null : new NeoVector3Int(vectorNode);
                    },
                    (node, v) => RequireWritable<NeoMemberVector3IntWritable>(node, member)
                        .Set(v is null ? (Vector3Int?)null : v.Value),
                    v => NeoValueWritePayload.FromValue(
                        v is null ? null : NeoGeneratedTypesSupport.Vector3IntValue(v.Value))));
            }
            if (typeof(T) == typeof(NeoReadOnlyVector3Int))
            {
                return Adapt<T, NeoReadOnlyVector3Int?>(new NeoGenericBinding<NeoReadOnlyVector3Int?>(
                    MemberKind.Vector3Int,
                    node =>
                    {
                        var vectorNode = RequireNode<NeoMemberVector3Int>(node, member);
                        return vectorNode.value?.value is null
                            ? null
                            : new NeoReadOnlyVector3Int(vectorNode);
                    },
                    (node, v) => RequireWritable<NeoMemberVector3IntWritable>(node, member)
                        .Set(v is null ? (Vector3Int?)null : v.Value),
                    v => NeoValueWritePayload.FromValue(
                        v is null ? null : NeoGeneratedTypesSupport.Vector3IntValue(v.Value))));
            }
            if (typeof(T) == typeof(Vector3Int?))
            {
                return Adapt<T, Vector3Int?>(new NeoGenericBinding<Vector3Int?>(
                    MemberKind.Vector3Int,
                    node => ReadVector3Int(node, member),
                    (node, v) => RequireWritable<NeoMemberVector3IntWritable>(node, member).Set(v),
                    v => NeoValueWritePayload.FromValue(
                        v.HasValue ? NeoGeneratedTypesSupport.Vector3IntValue(v.Value) : null)));
            }
            if (typeof(T) == typeof(Vector3Int))
            {
                return Adapt<T, Vector3Int>(new NeoGenericBinding<Vector3Int>(
                    MemberKind.Vector3Int,
                    node => ReadVector3Int(node, member) ?? throw MissingValue<T>(member),
                    (node, v) => RequireWritable<NeoMemberVector3IntWritable>(node, member).Set(v),
                    v => NeoValueWritePayload.FromValue(NeoGeneratedTypesSupport.Vector3IntValue(v))));
            }
            throw Mismatch<T>(
                member,
                "NeoReadOnlyVector3Int', 'NeoVector3Int', 'Vector3Int' or 'Vector3Int?");
        }

        private static Vector3Int? ReadVector3Int(NeoMember node, Member member)
        {
            var raw = RequireNode<NeoMemberVector3Int>(node, member).value?.value;
            return raw is null ? null : NeoGeneratedTypesSupport.ReadVector3IntValue(raw);
        }

        // ------------------------------------------------------------------
        // File codecs.
        // ------------------------------------------------------------------

        private static NeoGenericBinding<T> SpriteCodec<T>(NeoClient client, Member member)
        {
            if (typeof(T) != typeof(Sprite))
            {
                throw Mismatch<T>(member, "UnityEngine.Sprite");
            }
            return Adapt<T, Sprite?>(new NeoGenericBinding<Sprite?>(
                MemberKind.Sprite,
                node => RequireNode<NeoMemberSprite>(node, member).Resolve(),
                (node, v) => RequireWritable<NeoMemberSpriteWritable>(node, member).Set(v),
                v => NeoValueWritePayload.FromValue(
                    NeoGeneratedTypesSupport.SpriteValue(client, v, null, member.name))));
        }

        private static NeoGenericBinding<T> AudioCodec<T>(NeoClient client, Member member)
        {
            if (typeof(T) != typeof(AudioClip))
            {
                throw Mismatch<T>(member, "UnityEngine.AudioClip");
            }
            return Adapt<T, AudioClip?>(new NeoGenericBinding<AudioClip?>(
                MemberKind.Audio,
                node =>
                {
                    var resolved = RequireNode<NeoMemberAudio>(node, member).Resolve();
                    if (resolved is null && member.Requirement == NeoMemberRequirementKind.Required)
                    {
                        throw new InvalidOperationException(
                            $"Required Audio '{member.name}' ({member.id}) has no synchronized asset.");
                    }
                    return resolved;
                },
                (node, v) => RequireWritable<NeoMemberAudioWritable>(node, member).Set(v),
                v => NeoValueWritePayload.FromValue(
                    NeoGeneratedTypesSupport.AudioValue(client, v, null, member.name))));
        }

        // ------------------------------------------------------------------
        // A single enum declaration supplies optional, scalar and set codecs.
        // ------------------------------------------------------------------

        private static NeoGenericBinding<T> EnumCodec<T>(NeoClient client, Member member)
        {
            bool multiSelect = member is EnumMember enumMember && enumMember.Selection == NeoMemberSelectionKind.Multi;
            if (multiSelect)
            {
                if (typeof(T) == typeof(string[]))
                {
                    return Adapt<T, string[]>(new NeoGenericBinding<string[]>(
                        MemberKind.Enum,
                        node => RequireNode<NeoMemberEnum>(node, member).Selected(),
                        (node, v) => RequireWritable<NeoMemberEnumWritable>(node, member).Set(v),
                        v => NeoValueWritePayload.FromValue(v)));
                }
                if (Factories<T>.EnumSet is null)
                    DeclaredEnum(client, member)?.BindSet();
                return RegisteredCodec<T>(client, member, Factories<T>.EnumSet);
            }
            if (typeof(T) == typeof(string))
            {
                return Adapt<T, string?>(new NeoGenericBinding<string?>(
                    MemberKind.Enum,
                    node => NeoGeneratedTypesSupport.ReadSingleSelected(
                        RequireNode<NeoMemberEnum>(node, member)),
                    (node, v) => RequireWritable<NeoMemberEnumWritable>(node, member)
                        .Set(v is null ? null : new[] { v }, owned: true),
                    v => NeoValueWritePayload.FromValue(v is null ? null : new[] { v })));
            }
            if (Factories<T>.Enum is null)
            {
                if (typeof(T).IsEnum)
                    NeoEnumBindings.For(typeof(T))?.BindScalar();
                else
                    DeclaredEnum(client, member)?.BindOptional();
            }
            return RegisteredCodec<T>(client, member, Factories<T>.Enum);
        }

        // A set or nullable slot names the wrapper. Its declaration supplies the enum.
        private static NeoEnumBindings? DeclaredEnum(NeoClient client, Member member) =>
            member is EnumMember { enumId: { } id } && client.TypeArguments.TryGetEnumType(id, out var type)
                ? NeoEnumBindings.For(type)
                : null;

        private static (Func<string, TEnum> FromOptionId, Func<TEnum, string> ToOptionId)
            RequireEnumOptions<TEnum, TCodec>(Member member)
            where TEnum : struct, System.Enum
        {
            var options = NeoEnumOptions<TEnum>.Current
                ?? throw Mismatch<TCodec>(member, "a registered enum with option conversions");
            return (options.From, options.To);
        }

        private static NeoGenericBinding<TEnum> CreateEnumCodec<TEnum>(NeoClient client, Member member)
            where TEnum : struct, System.Enum
        {
            var (fromOptionId, toOptionId) = RequireEnumOptions<TEnum, TEnum>(member);
            return new NeoGenericBinding<TEnum>(
                MemberKind.Enum,
                node =>
                {
                    string? selected = NeoGeneratedTypesSupport.ReadSingleSelected(
                        RequireNode<NeoMemberEnum>(node, member));
                    return selected is null
                        ? throw new InvalidOperationException(
                            $"Required enum '{member.name}' ({member.id}) has no selected option.")
                        : fromOptionId(selected);
                },
                (node, v) => RequireWritable<NeoMemberEnumWritable>(node, member)
                    .Set(new[] { toOptionId(v) }, owned: true),
                v => NeoValueWritePayload.FromValue(new[] { toOptionId(v) }));
        }

        private static NeoGenericBinding<TEnum?> CreateOptionalEnumCodec<TEnum>(NeoClient client, Member member)
            where TEnum : struct, System.Enum
        {
            var (fromOptionId, toOptionId) = RequireEnumOptions<TEnum, TEnum?>(member);
            return new NeoGenericBinding<TEnum?>(
                MemberKind.Enum,
                node => NeoGeneratedTypesSupport.ReadEnumSingle(
                    RequireNode<NeoMemberEnum>(node, member).Selected(),
                    fromOptionId),
                (node, v) => RequireWritable<NeoMemberEnumWritable>(node, member)
                    .Set(v is null ? null : new[] { toOptionId(v.Value) }, owned: true),
                v => NeoValueWritePayload.FromValue(v is null ? null : new[] { toOptionId(v.Value) }));
        }

        private static NeoGenericBinding<NeoReadOnlyEnumSet<TEnum>> CreateReadOnlyEnumSetCodec<TEnum>(
            NeoClient client,
            Member member)
            where TEnum : struct, System.Enum
        {
            var (fromOptionId, toOptionId) = RequireEnumOptions<TEnum, NeoReadOnlyEnumSet<TEnum>>(member);
            return new NeoGenericBinding<NeoReadOnlyEnumSet<TEnum>>(
                MemberKind.Enum,
                node => new NeoReadOnlyEnumSet<TEnum>(
                    client,
                    RequireNode<NeoMemberEnum>(node, member),
                    fromOptionId,
                    toOptionId),
                (node, v) => throw CollectionAssignment(member),
                v => throw CollectionSerialize(member));
        }

        private static NeoGenericBinding<NeoEnumSet<TEnum>> CreateEnumSetCodec<TEnum>(
            NeoClient client,
            Member member)
            where TEnum : struct, System.Enum
        {
            var (fromOptionId, toOptionId) = RequireEnumOptions<TEnum, NeoEnumSet<TEnum>>(member);
            return new NeoGenericBinding<NeoEnumSet<TEnum>>(
                MemberKind.Enum,
                node =>
                {
                    var enumNode = RequireNode<NeoMemberEnum>(node, member);
                    return new NeoEnumSet<TEnum>(
                        client,
                        enumNode,
                        () => RequireWritable<NeoMemberEnumWritable>(enumNode, member),
                        fromOptionId,
                        toOptionId);
                },
                (node, v) => throw CollectionAssignment(member),
                v => throw CollectionSerialize(member));
        }

        // ------------------------------------------------------------------
        // Class codecs share the generated project's registered factories with variants.
        // ------------------------------------------------------------------

        private static NeoGenericBinding<T> ClassCodec<T>(NeoClient client, Member member)
        {
            if (member is not ClassMember classMember)
            {
                throw new InvalidOperationException(
                    $"NeoGenericBindings: member '{member.name}' ({member.id}) reports kind Class but is a {NeoDiagnostic.NameOf(member)} record — the export is corrupt.");
            }
            if (typeof(T).IsInterface)
                return InterfaceCodec<T>(client, member);
            var (create, createWritable) = client.ClassFactories(typeof(T));
            if (create is null && createWritable is null)
            {
                throw Mismatch<T>(
                    member,
                    $"a generated class for class '{classMember.DeclaredTypeId}' exposing the generated Create/CreateWritable factory");
            }
            return new NeoGenericBinding<T>(
                MemberKind.Class,
                node =>
                {
                    var classNode = RequireNode<NeoMemberClass>(node, member);
                    if (classNode.value is null)
                    {
                        if (member.Requirement == NeoMemberRequirementKind.Required)
                        {
                            throw new InvalidOperationException(
                                $"Required class member '{member.name}' ({member.id}) has no value.");
                        }
                        return default!;
                    }
                    object? resolved;
                    if (classNode is NeoMemberClassWritable writableNode
                        && createWritable is not null)
                    {
                        resolved = createWritable(client, writableNode);
                    }
                    else if (create is not null)
                    {
                        resolved = create(client, classNode);
                    }
                    else
                    {
                        throw new InvalidOperationException(
                            $"Class generic member '{member.name}' ({member.id}) resolved a read-only node, but '{NeoDiagnostic.FullNameOf(typeof(T))}' only exposes CreateWritable.");
                    }
                    if (resolved is not T typed)
                    {
                        throw new InvalidOperationException(
                            $"Class generic member '{member.name}' ({member.id}) resolved a '{NeoDiagnostic.FullNameOf(resolved)}', which is not the generic argument '{NeoDiagnostic.FullNameOf(typeof(T))}' — the stored value's classId does not match the closed construction (authoring-time signature validation should make this unreachable).");
                    }
                    return typed;
                },
                (node, v) => AssignClassThroughParent(node, member, SerializeClass(member, v)),
                v => SerializeClass(member, v));
        }

        /// <summary>
        /// P113 §6. A Generic slot bound to an interface reads through
        /// <see cref="NeoGeneratedTypesSupport.ResolveInterfaceValue{I}"/>. Its
        /// writes reach the slot's closed-or-determined check through the
        /// parent's <c>SetSerializedValue</c>.
        /// </summary>
        private static NeoGenericBinding<T> InterfaceCodec<T>(NeoClient client, Member member)
        {
            return new NeoGenericBinding<T>(
                MemberKind.Class,
                node =>
                {
                    var classNode = RequireNode<NeoMemberClass>(node, member);
                    if (classNode.value?.value is null)
                    {
                        if (member.Requirement == NeoMemberRequirementKind.Required)
                        {
                            throw new InvalidOperationException(
                                $"Required class member '{member.name}' ({member.id}) has no value.");
                        }
                        return default!;
                    }
                    return (T)NeoGeneratedTypesSupport.ResolveInterfaceObject<T>(client, classNode, readOnly: false);
                },
                (node, v) => AssignClassThroughParent(
                    node,
                    member,
                    NeoGeneratedTypesSupport.InterfaceValueReference(v, member.name)),
                v => NeoGeneratedTypesSupport.InterfaceValueReference(v, member.name));
        }

        /// <summary>
        /// P127 §1.2, §14. An <c>object</c> slot reads as null, a generated
        /// class value or the C# value its box holds; a write stores a box
        /// or holds the class value. A collection entry serializes the same
        /// payload into its collection.
        /// </summary>
        private static NeoGenericBinding<T> ObjectCodec<T>(NeoClient client, Member member, NeoMember? collection)
        {
            if (member is not ObjectMember slot)
            {
                throw new InvalidOperationException(
                    $"NeoGenericBindings: member '{member.name}' ({member.id}) reports kind Object but is a {NeoDiagnostic.NameOf(member)} record — the export is corrupt.");
            }
            Type expected = NeoGeneratedTypesSupport.ClrTypeOf(client, TypeBinding.Closed(new TypeHead(MemberKind.Object, true, objectType: slot.objectType)))!;
            if (typeof(T) != expected)
                throw Mismatch<T>(member, NeoDiagnostic.FullNameOf(expected));
            return new NeoGenericBinding<T>(
                MemberKind.Object,
                node =>
                {
                    object? read = RequireNode<NeoMemberObject>(node, member).ReadObject();
                    if (read is null && member.Requirement == NeoMemberRequirementKind.Required)
                        throw new InvalidOperationException($"Required object member '{member.name}' ({member.id}) has no value.");
                    return (T)read!;
                },
                (node, value) => AssignClassThroughParent(
                    node,
                    member,
                    NeoGeneratedTypesSupport.ObjectValue(client, RequireNode<NeoMemberObject>(node, member), value)),
                value => NeoGeneratedTypesSupport.ObjectEntryValue(
                    client,
                    slot,
                    collection ?? throw new InvalidOperationException($"Object member '{member.name}' ({member.id}) serializes only into its collection."),
                    value));
        }

        private static void AssignClassThroughParent(NeoMember node, Member member, NeoValueWritePayload? payload)
        {
            if (node.parent is not NeoMemberClassWritable parentRecord)
            {
                throw new InvalidOperationException(
                    $"Cannot assign class generic member '{member.name}' ({member.id}): the node has no writable class parent to rebind through.");
            }
            if (!parentRecord.TryGetSchemaKeyForChild(node, out string? schemaKey))
            {
                throw new InvalidOperationException(
                    $"Cannot assign class generic member '{member.name}' ({member.id}): the node is not a registered schema field of its parent.");
            }
            parentRecord.SetSerializedValue(schemaKey, payload);
        }

        private static NeoValueWritePayload? SerializeClass<T>(Member member, T value)
        {
            if (value is null)
                return null;
            if (member is ClassMember { DeclaredInterfaceId: not null })
                return NeoGeneratedTypesSupport.InterfaceValueReference(value, member.name);
            if (value is INeoValueReference reference)
            {
                return NeoGeneratedTypesSupport.ValueReference(reference);
            }
            throw new InvalidOperationException(
                $"Cannot serialize '{NeoDiagnostic.FullNameOf(value)}' for class generic member '{member.name}' ({member.id}): the value does not expose a backing value id (INeoValueReference).");
        }

        // ------------------------------------------------------------------
        // Collection codecs — T is a closed NeoReadOnlyList<>/NeoList<>/
        // NeoReadOnlyDictionary<>/NeoDictionary<> construction; the entry
        // codec resolves recursively from the collection node's substituted
        // entry member.
        // ------------------------------------------------------------------

        private static NeoGenericBinding<T> TupleCodec<T>(NeoClient client, Member member, NeoMember? context)
        {
            Type projection = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
            if (!projection.IsValueType || !typeof(System.Runtime.CompilerServices.ITuple).IsAssignableFrom(projection))
                throw Mismatch<T>(member, "ValueTuple");
            return new NeoGenericBinding<T>(
                MemberKind.Tuple,
                node => NeoGeneratedTypesSupport.ReadStoredTuple<T>(client, RequireNode<NeoMemberTuple>(node, member)),
                (node, value) => AssignClassThroughParent(node, member, NeoGeneratedTypesSupport.TupleValue(client, node, value)),
                value => NeoGeneratedTypesSupport.TupleValue(client,
                    context ?? throw new InvalidOperationException("Tuple serialization requires its collection or slot context."), value));
        }

        // A projected interface can have different backing members. For example,
        // INeoReadOnlySet<T> can be an ordinary set, a lookup or an enum selection.
        private static class Factories<T>
        {
            // Scalar entries also reach this check. Cache a successful probe
            // once per T, without poisoning the type if a binding fails.
            private static volatile bool wrapperChecked;

            internal static void EnsureWrapper()
            {
                if (wrapperChecked)
                    return;
                NeoGeneratedTypesSupport.BindCollection(typeof(T));
                wrapperChecked = true;
            }

            internal static Func<NeoClient, Member, object>? List;
            internal static Func<NeoClient, Member, object>? Set;
            internal static Func<NeoClient, Member, object>? Dictionary;
            internal static Func<NeoClient, Member, object>? KeyedDictionary;
            internal static Func<NeoClient, Member, object>? Enum;
            internal static Func<NeoClient, Member, object>? EnumSet;
            internal static Func<NeoClient, Member, object>? LookupSet;
            internal static Func<NeoClient, Member, NeoMember?, NeoGenericBinding<T>>? Reference;
            internal static Func<NeoClient, NeoMember, INeoReadOnlySet<T>>? SelectedEnumSet;
        }

        /// <summary>Registers the closed collection projections used by generated generic slots.</summary>
        public static void RegisterList<T>()
        {
            NeoGeneratedTypesSupport.RegisterBoxViews<NeoReadOnlyList<T>, NeoList<T>>(typeof(NeoList<>), typeof(T));
            Factories<NeoList<T>>.List = CreateListCodec<T>;
            Factories<IReadOnlyList<T>>.List = Factories<NeoReadOnlyList<T>>.List = CreateReadOnlyListCodec<T>;
        }

        public static void RegisterSet<T>()
        {
            NeoGeneratedTypesSupport.RegisterBoxViews<NeoReadOnlySet<T>, NeoSet<T>>(typeof(NeoSet<>), typeof(T));
            Factories<NeoSet<T>>.Set = CreateSetCodec<T>;
            Factories<INeoReadOnlySet<T>>.Set = Factories<NeoReadOnlySet<T>>.Set = CreateReadOnlySetCodec<T>;
        }

        public static void RegisterDictionary<T>()
        {
            NeoGeneratedTypesSupport.RegisterBoxViews<NeoReadOnlyDictionary<T>, NeoDictionary<T>>(typeof(NeoDictionary<>), typeof(T));
            Factories<NeoDictionary<T>>.Dictionary = CreateDictionaryCodec<T>;
            Factories<IReadOnlyDictionary<string, T>>.Dictionary = Factories<NeoReadOnlyDictionary<T>>.Dictionary = CreateReadOnlyDictionaryCodec<T>;
        }

        public static void RegisterDictionary<TKey, T>() where TKey : notnull
        {
            NeoGeneratedTypesSupport.RegisterBoxViews<NeoReadOnlyDictionary<TKey, T>, NeoDictionary<TKey, T>>(typeof(NeoDictionary<,>), typeof(T), typeof(TKey));
            Factories<NeoDictionary<TKey, T>>.KeyedDictionary = CreateKeyedDictionaryCodec<TKey, T>;
            Factories<IReadOnlyDictionary<TKey, T>>.KeyedDictionary = Factories<NeoReadOnlyDictionary<TKey, T>>.KeyedDictionary = CreateReadOnlyKeyedDictionaryCodec<TKey, T>;
        }

        public static void RegisterLookupSet<T>()
        {
            NeoGeneratedTypesSupport.RegisterBoxViews<NeoReadOnlyLookupSet<T>, NeoLookupSet<T>>(typeof(NeoLookupSet<>), typeof(T));
            Factories<NeoLookupSet<T>>.LookupSet = CreateLookupSetCodec<T>;
            Factories<INeoReadOnlySet<T>>.LookupSet = Factories<NeoReadOnlyLookupSet<T>>.LookupSet = CreateReadOnlyLookupSetCodec<T>;
        }

        public static void RegisterReference<T>()
        {
            Factories<NeoReference<T>?>.Reference = CreateReferenceCodec<T>;
            Factories<NeoLookupSet<NeoReference<T>>>.LookupSet = CreateReferenceSetCodec<T>;
            Factories<INeoReadOnlySet<NeoReference<T>>>.LookupSet = Factories<NeoReadOnlyLookupSet<NeoReference<T>>>.LookupSet = CreateReadOnlyReferenceSetCodec<T>;
            NeoGeneratedTypesSupport.RegisterReference<T>();
            NeoGeneratedTypesSupport.RegisterBoxViews<NeoReference<T>, NeoReference<T>>(typeof(NeoReference<>), typeof(T));
            NeoGeneratedTypesSupport.RegisterBoxViews<NeoReadOnlyLookupSet<NeoReference<T>>, NeoLookupSet<NeoReference<T>>>(typeof(NeoLookupSet<>), typeof(NeoReference<T>));
        }

        // Each shape is independent. A scalar read should never initialize a set,
        // a boxed reader, or a nullable codec for the same enum.
        internal static void BindScalar<T>() where T : struct, System.Enum =>
            Factories<T>.Enum ??= CreateEnumCodec<T>;

        internal static void BindOptional<T>() where T : struct, System.Enum =>
            Factories<T?>.Enum ??= CreateOptionalEnumCodec<T>;

        internal static void BindSet<T>() where T : struct, System.Enum
        {
            Factories<NeoEnumSet<T>>.EnumSet ??= CreateEnumSetCodec<T>;
            Factories<INeoReadOnlySet<T>>.EnumSet ??= Factories<NeoReadOnlyEnumSet<T>>.EnumSet ??= CreateReadOnlyEnumSetCodec<T>;
        }

        internal static void BindSelectedSet<T>() where T : struct, System.Enum =>
            Factories<T>.SelectedEnumSet ??= Referenced<NeoReadOnlyEnumSet<T>, NeoEnumSet<T>>;

        private static NeoGenericBinding<T> RegisteredCodec<T>(NeoClient client, Member member, Func<NeoClient, Member, object>? factory)
        {
            if (factory is null)
                throw Mismatch<T>(member, "a projection registered by the generated project or NeoGenericBindings");
            object codec = factory(client, member);
            if (codec is NeoGenericBinding<T> exact)
                return exact;
            if (codec is INeoBindingReader<T> reader)
                return new NeoGenericBinding<T>(member.kind, reader.Read,
                    (node, value) => throw CollectionAssignment(member),
                    value => throw CollectionSerialize(member));
            throw Mismatch<T>(member, "a compatible generated projection");
        }

        private static NeoGenericBinding<NeoReadOnlyList<TEntry>> CreateReadOnlyListCodec<TEntry>(
            NeoClient client,
            Member member)
        {
            return new NeoGenericBinding<NeoReadOnlyList<TEntry>>(
                MemberKind.List,
                node =>
                {
                    var listNode = RequireNode<NeoMemberList>(node, member);
                    NeoGenericBinding<TEntry>? entryCodec = null;
                    return new NeoReadOnlyList<TEntry>(
                        client,
                        listNode,
                        (c, child) =>
                        {
                            entryCodec ??= ResolveForMember<TEntry>(c, listNode.EntryMember);
                            return entryCodec.Read(child);
                        });
                },
                (node, v) => throw CollectionAssignment(member),
                v => throw CollectionSerialize(member));
        }

        private static NeoGenericBinding<NeoList<TEntry>> CreateListCodec<TEntry>(
            NeoClient client,
            Member member)
        {
            return new NeoGenericBinding<NeoList<TEntry>>(
                MemberKind.List,
                node =>
                {
                    var listNode = RequireNode<NeoMemberList>(node, member);
                    NeoGenericBinding<TEntry>? entryCodec = null;
                    NeoGenericBinding<TEntry> EntryCodec()
                    {
                        entryCodec ??= ResolveForMember<TEntry>(client, listNode.EntryMember, listNode);
                        return entryCodec;
                    }
                    return new NeoList<TEntry>(
                        client,
                        listNode,
                        () => listNode as NeoMemberListWritable
                            ?? throw new InvalidOperationException(
                                $"Cannot mutate list generic member '{member.name}' ({member.id}): the node is the read-only NeoMemberList; writes require Save/Session ownership."),
                        (c, child) => EntryCodec().Read(child),
                        item => EntryCodec().Serialize(item));
                },
                (node, v) => throw CollectionAssignment(member),
                v => throw CollectionSerialize(member));
        }

        private static NeoGenericBinding<NeoReadOnlySet<TEntry>> CreateReadOnlySetCodec<TEntry>(
            NeoClient client,
            Member member)
        {
            return new NeoGenericBinding<NeoReadOnlySet<TEntry>>(
                MemberKind.Set,
                node =>
                {
                    var setNode = RequireNode<NeoMemberList>(node, member);
                    NeoGenericBinding<TEntry>? entryCodec = null;
                    NeoGenericBinding<TEntry> EntryCodec()
                    {
                        entryCodec ??= ResolveForMember<TEntry>(client, setNode.EntryMember, setNode);
                        return entryCodec;
                    }
                    return new NeoReadOnlySet<TEntry>(
                        client,
                        setNode,
                        (c, child) => EntryCodec().Read(child),
                        item => EntryCodec().Serialize(item));
                },
                (node, v) => throw CollectionAssignment(member),
                v => throw CollectionSerialize(member));
        }

        private static NeoGenericBinding<NeoSet<TEntry>> CreateSetCodec<TEntry>(
            NeoClient client,
            Member member)
        {
            return new NeoGenericBinding<NeoSet<TEntry>>(
                MemberKind.Set,
                node =>
                {
                    var setNode = RequireNode<NeoMemberList>(node, member);
                    NeoGenericBinding<TEntry>? entryCodec = null;
                    NeoGenericBinding<TEntry> EntryCodec()
                    {
                        entryCodec ??= ResolveForMember<TEntry>(client, setNode.EntryMember, setNode);
                        return entryCodec;
                    }
                    return new NeoSet<TEntry>(
                        client,
                        setNode,
                        () => setNode as NeoMemberListWritable
                            ?? throw new InvalidOperationException(
                                $"Cannot mutate set generic member '{member.name}' ({member.id}): the node is the read-only NeoMemberList; writes require Save/Session ownership."),
                        (c, child) => EntryCodec().Read(child),
                        item => EntryCodec().Serialize(item));
                },
                (node, v) => throw CollectionAssignment(member),
                v => throw CollectionSerialize(member));
        }

        private static NeoGenericBinding<NeoReadOnlyDictionary<TEntry>> CreateReadOnlyDictionaryCodec<TEntry>(
            NeoClient client,
            Member member)
        {
            return new NeoGenericBinding<NeoReadOnlyDictionary<TEntry>>(
                MemberKind.Dictionary,
                node =>
                {
                    var dictionaryNode = RequireNode<NeoMemberDictionary>(node, member);
                    NeoGenericBinding<TEntry>? entryCodec = null;
                    return new NeoReadOnlyDictionary<TEntry>(
                        client,
                        dictionaryNode,
                        (c, child) =>
                        {
                            entryCodec ??= ResolveForMember<TEntry>(
                                c, dictionaryNode.EntryMember);
                            return entryCodec.Read(child);
                        });
                },
                (node, v) => throw CollectionAssignment(member),
                v => throw CollectionSerialize(member));
        }

        private static NeoGenericBinding<NeoDictionary<TEntry>> CreateDictionaryCodec<TEntry>(
            NeoClient client,
            Member member)
        {
            return new NeoGenericBinding<NeoDictionary<TEntry>>(
                MemberKind.Dictionary,
                node =>
                {
                    var dictionaryNode = RequireNode<NeoMemberDictionary>(node, member);
                    NeoGenericBinding<TEntry>? entryCodec = null;
                    NeoGenericBinding<TEntry> EntryCodec()
                    {
                        entryCodec ??= ResolveForMember<TEntry>(
                            client, dictionaryNode.EntryMember, dictionaryNode);
                        return entryCodec;
                    }
                    return new NeoDictionary<TEntry>(
                        client,
                        dictionaryNode,
                        () => dictionaryNode as NeoMemberDictionaryWritable
                            ?? throw new InvalidOperationException(
                                $"Cannot mutate dictionary generic member '{member.name}' ({member.id}): the node is the read-only NeoMemberDictionary; writes require Save/Session ownership."),
                        (c, child) => EntryCodec().Read(child),
                        item => EntryCodec().Serialize(item));
                },
                (node, v) => throw CollectionAssignment(member),
                v => throw CollectionSerialize(member));
        }

        private static (Func<string, TKey>?, Func<TKey, string>?) DictionaryKeyOptions<TKey>(Member member)
            where TKey : notnull
        {
            if (member is DictionaryMember { KeyKind: NeoDictionaryKeyKind.Value })
                return (null, null);
            if (!typeof(TKey).IsEnum)
                throw Mismatch<TKey>(member, "a generated enum key");
            return (
                id => (TKey)(NeoScriptValueMarshaller.EnumFromOptionId(typeof(TKey), id)
                    ?? throw Mismatch<TKey>(member, "an enum with generated options")),
                key => NeoScriptValueMarshaller.EnumOptionId(key)
                    ?? throw Mismatch<TKey>(member, "an enum with generated options"));
        }

        private static NeoGenericBinding<NeoReadOnlyDictionary<TKey, TEntry>> CreateReadOnlyKeyedDictionaryCodec<TKey, TEntry>(
            NeoClient client,
            Member member)
            where TKey : notnull
        {
            var (fromOptionId, toOptionId) = DictionaryKeyOptions<TKey>(member);
            return new NeoGenericBinding<NeoReadOnlyDictionary<TKey, TEntry>>(
                MemberKind.Dictionary,
                node =>
                {
                    var dictionaryNode = RequireNode<NeoMemberDictionary>(node, member);
                    NeoGenericBinding<TEntry>? entryCodec = null;
                    return new NeoReadOnlyDictionary<TKey, TEntry>(
                        client,
                        dictionaryNode,
                        (c, child) =>
                        {
                            entryCodec ??= ResolveForMember<TEntry>(c, dictionaryNode.EntryMember, dictionaryNode);
                            return entryCodec.Read(child);
                        },
                        fromOptionId,
                        toOptionId);
                },
                (node, v) => throw CollectionAssignment(member),
                v => throw CollectionSerialize(member));
        }

        private static NeoGenericBinding<NeoDictionary<TKey, TEntry>> CreateKeyedDictionaryCodec<TKey, TEntry>(
            NeoClient client,
            Member member)
            where TKey : notnull
        {
            var (fromOptionId, toOptionId) = DictionaryKeyOptions<TKey>(member);
            return new NeoGenericBinding<NeoDictionary<TKey, TEntry>>(
                MemberKind.Dictionary,
                node =>
                {
                    var dictionaryNode = RequireNode<NeoMemberDictionary>(node, member);
                    NeoGenericBinding<TEntry>? entryCodec = null;
                    NeoGenericBinding<TEntry> EntryCodec()
                    {
                        entryCodec ??= ResolveForMember<TEntry>(client, dictionaryNode.EntryMember, dictionaryNode);
                        return entryCodec;
                    }
                    return new NeoDictionary<TKey, TEntry>(
                        client,
                        dictionaryNode,
                        () => dictionaryNode as NeoMemberDictionaryWritable
                            ?? throw new InvalidOperationException(
                                $"Cannot mutate dictionary generic member '{member.name}' ({member.id}): the node is the read-only NeoMemberDictionary; writes require Save/Session ownership."),
                        (c, child) => EntryCodec().Read(child),
                        item => EntryCodec().Serialize(item),
                        fromOptionId,
                        toOptionId);
                },
                (node, v) => throw CollectionAssignment(member),
                v => throw CollectionSerialize(member));
        }

        // ------------------------------------------------------------------
        // Lookup codecs (P112 §8). A Lookup to a value slot reads as a
        // NeoReference<T>; a multi-select Lookup reads as a Lookup set.
        // ------------------------------------------------------------------

        private static NeoGenericBinding<T> LookupCodec<T>(NeoClient client, Member member, NeoMember? collection)
        {
            if (member is LookupMember { Selection: NeoMemberSelectionKind.Multi })
            {
                // INeoReadOnlySet<T> can also have an ordinary set codec.
                // The lookup registration is independent of that first probe.
                if (Factories<T>.LookupSet is null)
                    NeoGeneratedTypesSupport.BindCollection(typeof(T), lookup: true);
                return RegisteredCodec<T>(client, member, Factories<T>.LookupSet);
            }
            if (Factories<T>.Reference is null)
                Factories<T>.EnsureWrapper();
            if (Factories<T>.Reference is { } reference)
                return reference(client, member, collection);
            return CreateHandleReferenceCodec<T>(client, member, collection);
        }

        private static NeoGenericBinding<NeoReference<TTarget>?> CreateReferenceCodec<TTarget>(
            NeoClient client,
            Member member,
            NeoMember? collection)
        {
            return new NeoGenericBinding<NeoReference<TTarget>?>(
                MemberKind.Lookup,
                node => NeoGeneratedTypesSupport.ReadReference<TTarget>(client, RequireNode<NeoMemberLookup>(node, member)),
                (node, v) => WriteReference(client, member, node, v),
                v => SerializeReference(client, member, collection, v));
        }

        /// <summary>A reference to a class or collection reads as the selected row's own value.</summary>
        private static NeoGenericBinding<T> CreateHandleReferenceCodec<T>(
            NeoClient client,
            Member member,
            NeoMember? collection)
        {
            return new NeoGenericBinding<T>(
                MemberKind.Lookup,
                node => RequireNode<NeoMemberLookup>(node, member).GetFirstSelected() is { } selected
                    ? ResolveForMember<T>(client, selected.member).Read(selected)
                    : default!,
                (node, v) => WriteReference(client, member, node, v),
                v => SerializeReference(client, member, collection, v));
        }

        private static void WriteReference(NeoClient client, Member member, NeoMember node, object? value)
        {
            var lookup = RequireWritable<NeoMemberLookupWritable>(node, member);
            lookup.Set(NeoGeneratedTypesSupport.ReferenceSelection(client, lookup, value));
        }

        private static NeoValueWritePayload? SerializeReference(NeoClient client, Member member, NeoMember? collection, object? value)
        {
            if (collection is null)
            {
                throw new InvalidOperationException(
                    $"Reference member '{member.name}' ({member.id}) serializes only as a collection entry.");
            }
            return NeoGeneratedTypesSupport.ReferenceEntryValue(client, collection, value);
        }

        private static NeoGenericBinding<NeoReadOnlyLookupSet<TEntry>> CreateReadOnlyLookupSetCodec<TEntry>(
            NeoClient client,
            Member member)
        {
            return new NeoGenericBinding<NeoReadOnlyLookupSet<TEntry>>(
                MemberKind.Lookup,
                node => new NeoReadOnlyLookupSet<TEntry>(client, RequireNode<NeoMemberLookup>(node, member), LookupEntry<TEntry>(client)),
                (node, v) => throw CollectionAssignment(member),
                v => throw CollectionSerialize(member));
        }

        private static NeoGenericBinding<NeoLookupSet<TEntry>> CreateLookupSetCodec<TEntry>(
            NeoClient client,
            Member member)
        {
            return new NeoGenericBinding<NeoLookupSet<TEntry>>(
                MemberKind.Lookup,
                node =>
                {
                    var lookup = RequireNode<NeoMemberLookup>(node, member);
                    return new NeoLookupSet<TEntry>(client, lookup, () => WritableLookup(lookup, member), LookupEntry<TEntry>(client));
                },
                (node, v) => throw CollectionAssignment(member),
                v => throw CollectionSerialize(member));
        }

        private static NeoGenericBinding<NeoReadOnlyLookupSet<NeoReference<TTarget>>> CreateReadOnlyReferenceSetCodec<TTarget>(
            NeoClient client,
            Member member)
        {
            return new NeoGenericBinding<NeoReadOnlyLookupSet<NeoReference<TTarget>>>(
                MemberKind.Lookup,
                node =>
                {
                    var lookup = RequireNode<NeoMemberLookup>(node, member);
                    return new NeoReadOnlyLookupSet<NeoReference<TTarget>>(
                        client,
                        lookup,
                        id => NeoGeneratedTypesSupport.ReferenceEntry<TTarget>(client, lookup, id));
                },
                (node, v) => throw CollectionAssignment(member),
                v => throw CollectionSerialize(member));
        }

        private static NeoGenericBinding<NeoLookupSet<NeoReference<TTarget>>> CreateReferenceSetCodec<TTarget>(
            NeoClient client,
            Member member)
        {
            return new NeoGenericBinding<NeoLookupSet<NeoReference<TTarget>>>(
                MemberKind.Lookup,
                node =>
                {
                    var lookup = RequireNode<NeoMemberLookup>(node, member);
                    return new NeoLookupSet<NeoReference<TTarget>>(
                        client,
                        lookup,
                        () => WritableLookup(lookup, member),
                        id => NeoGeneratedTypesSupport.ReferenceEntry<TTarget>(client, lookup, id));
                },
                (node, v) => throw CollectionAssignment(member),
                v => throw CollectionSerialize(member));
        }

        private static NeoMemberLookupWritable WritableLookup(NeoMemberLookup lookup, Member member) =>
            lookup as NeoMemberLookupWritable
                ?? throw new InvalidOperationException(
                    $"Cannot mutate lookup generic member '{member.name}' ({member.id}): the node is the read-only NeoMemberLookup; writes require Save/Session ownership.");

        /// <summary>A class entry, read from its selected row.</summary>
        private static Func<NeoMember, TEntry> LookupEntry<TEntry>(NeoClient client) =>
            child => ResolveForMember<TEntry>(client, child.member).Read(child);

        private static NeoGenericBinding<T> DialogueLookupCodec<T>(NeoClient client, Member member)
        {
            if (typeof(T) == typeof(NeoDialogueReference))
            {
                return Adapt<T, NeoDialogueReference?>(new NeoGenericBinding<NeoDialogueReference?>(
                    MemberKind.DialogueLookup,
                    node => NeoGeneratedTypesSupport.ReadSingleSelected(RequireNode<NeoMemberDialogueLookup>(node, member)) is { } id
                        ? new NeoDialogueReference(client, id)
                        : null,
                    (node, v) => RequireWritable<NeoMemberDialogueLookupWritable>(node, member)
                        .Set(v is null ? null : new[] { v.Id }),
                    v => NeoValueWritePayload.FromValue(v is null ? null : new[] { v.Id })));
            }
            if (typeof(T) == typeof(INeoReadOnlySet<NeoDialogueReference>))
            {
                return new NeoGenericBinding<T>(MemberKind.DialogueLookup,
                    node => (T)(object)new NeoReadOnlyDialogueReferenceSet(client, RequireNode<NeoMemberDialogueLookup>(node, member)),
                    (node, value) => throw CollectionAssignment(member),
                    value => throw CollectionSerialize(member));
            }
            if (typeof(T) == typeof(NeoReadOnlyDialogueReferenceSet))
            {
                return Adapt<T, NeoReadOnlyDialogueReferenceSet>(new NeoGenericBinding<NeoReadOnlyDialogueReferenceSet>(
                    MemberKind.DialogueLookup,
                    node => new NeoReadOnlyDialogueReferenceSet(client, RequireNode<NeoMemberDialogueLookup>(node, member)),
                    (node, v) => throw CollectionAssignment(member),
                    v => throw CollectionSerialize(member)));
            }
            if (typeof(T) == typeof(NeoDialogueReferenceSet))
            {
                return Adapt<T, NeoDialogueReferenceSet>(new NeoGenericBinding<NeoDialogueReferenceSet>(
                    MemberKind.DialogueLookup,
                    node => new NeoDialogueReferenceSet(client, RequireWritable<NeoMemberDialogueLookupWritable>(node, member)),
                    (node, v) => throw CollectionAssignment(member),
                    v => throw CollectionSerialize(member)));
            }
            throw Mismatch<T>(member, "NeoDialogueReference', 'NeoReadOnlyDialogueReferenceSet' or 'NeoDialogueReferenceSet");
        }

        // ------------------------------------------------------------------
        // Referenced collections (P112 §8). A reference to a collection reads
        // as its writable view when the collection's store and member take
        // writes; TryWritable hands that view out.
        // ------------------------------------------------------------------

        /// <summary>
        /// The List or Dictionary a reference selects: <typeparamref name="TWritable"/>
        /// when its store takes writes and its member isn't readonly, else <typeparamref name="TView"/>.
        /// </summary>
        public static TView Referenced<TView, TWritable>(NeoClient client, NeoMember selected)
            where TWritable : TView
        {
            return TakesWrites(selected)
                ? ResolveForMember<TWritable>(client, selected.member).Read(selected)
                : ResolveForMember<TView>(client, selected.member).Read(selected);
        }

        /// <summary>
        /// The Set a reference selects: an owned Set, a multi-select Enum or
        /// DialogueLookup, or a Set of references, writable as <see cref="Referenced"/> decides.
        /// </summary>
        public static INeoReadOnlySet<T> ReferencedSet<T>(NeoClient client, NeoMember selected)
        {
            if (selected is NeoMemberEnum && Factories<T>.SelectedEnumSet is null)
                NeoEnumBindings.For(typeof(T))?.BindSelectedSet();
            return selected switch
            {
                NeoMemberList => Referenced<NeoReadOnlySet<T>, NeoSet<T>>(client, selected),
                NeoMemberEnum when Factories<T>.SelectedEnumSet is { } read => read(client, selected),
                NeoMemberLookup => Referenced<NeoReadOnlyLookupSet<T>, NeoLookupSet<T>>(client, selected),
                NeoMemberDialogueLookup => (INeoReadOnlySet<T>)(object)Referenced<NeoReadOnlyDialogueReferenceSet, NeoDialogueReferenceSet>(client, selected),
                _ => throw new InvalidOperationException(
                    $"A Set reference selects {NeoDiagnostic.NameOf(selected)} '{selected.member.name}', which is not a compatible Set."),
            };
        }

        private static bool TakesWrites(NeoMember node) =>
            node is NeoMemberListWritable
                or NeoMemberDictionaryWritable
                or NeoMemberEnumWritable
                or NeoMemberLookupWritable
                or NeoMemberDialogueLookupWritable
            && node.member.Mutability != NeoMemberMutabilityKind.ReadOnly;

        private static InvalidOperationException CollectionAssignment(Member member)
        {
            return new InvalidOperationException(
                $"Collection generic member '{member.name}' ({member.id}) cannot be assigned as a whole — mutate through the wrapper Read returns (Add/Remove/indexer).");
        }

        private static InvalidOperationException CollectionSerialize(Member member)
        {
            return new InvalidOperationException(
                $"Collection generic member '{member.name}' ({member.id}) cannot be serialized as a single write payload — nested collection entries are populated through their own wrappers.");
        }
    }
}
