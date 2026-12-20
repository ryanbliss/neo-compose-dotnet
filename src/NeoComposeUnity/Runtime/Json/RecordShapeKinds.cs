// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NeoCompose.Runtime.Json
{
    // Persisted ordinals are append-only. Zero is the wire default and may be
    // omitted by exporters.
    public enum NeoClassModifierKind
    {
        Open = 0, Abstract = 1, Sealed = 2, Closed = 3, Record = 4
    }
    public enum NeoClassVisibilityKind
    {
        Visible = 0, Hidden = 1
    }
    public enum NeoMemberModifierKind
    {
        Virtual = 0, Sealed = 1, Abstract = 2, Static = 3
    }
    public enum NeoMemberAccessKind
    {
        Public = 0, Protected = 1, Private = 2
    }
    /// <summary>P127 §5. How a field member was declared; absent means Field.</summary>
    public enum NeoMemberDeclarationFormKind
    {
        Field = 0, AutoProperty = 1
    }
    public enum NeoStringFormatKind
    {
        Localized = 0, Plain = 1
    }
    public enum NeoMemberSearchByKind
    {
        None = 0, MemberKey = 1
    }
    public enum NeoDictionaryKeyKind
    {
        String = 0, Enum = 1, Value = 2
    }
    public enum NeoListKind
    {
        Ordered = 0, Unordered = 1
    }
    public enum NeoInterfaceMemberKind
    {
        Property = 0, Function = 1, Field = 2
    }
    public enum NeoGenericParamConstraintKind
    {
        Class = 0, Enum = 1, Interface = 2, AnyEnum = 3
    }
    /// <summary>P127 §4.8. Absent on a declaration means invariant.</summary>
    public enum NeoGenericParamVarianceKind
    {
        Out = 0, In = 1
    }
    /// <summary>P127 §1.3. The built-in type declaring an Object slot; absent means <c>object</c>.</summary>
    public enum NeoObjectTypeKind
    {
        ValueType = 0, Enum = 1, Type = 2, CultureInfo = 3, NumberFormatInfo = 4, BuiltInComparer = 5
    }
    /// <summary>P127 §9.5. A stored Set or Dictionary comparer; absent means the default.</summary>
    public enum NeoCollectionComparerKind
    {
        BuiltIn = 0, Value = 1
    }
    /// <summary>P127 §12.1. Which built-in comparer a <c>BuiltInComparer</c> payload holds.</summary>
    public enum NeoBuiltInComparerKind
    {
        Default = 0, ReferenceEquality = 1, SetEquality = 2, Create = 3
    }
    public enum NeoComparerFamilyKind
    {
        Equality = 0, Comparison = 1
    }
    /// <summary>P127 §4.3. A parameter's passing mode; absent means by value.</summary>
    public enum NeoParameterModeKind
    {
        Out = 0
    }
    public enum NeoMemberRequirementKind
    {
        Optional = 0, Required = 1
    }
    public enum NeoMemberMutabilityKind
    {
        Mutable = 0, ReadOnly = 1
    }
    public enum NeoMemberSelectionKind
    {
        Single = 0, Multi = 1
    }
    /// <summary>
    /// How a member's materialized value is distributed across storage rows
    /// (P76 §1). Mirrors the TS-side <c>NeoSubtreeDistributionKind</c> in
    /// <c>src/models/members/member-subtree-distribution.ts</c>; the authored
    /// <c>.neo</c> vocabulary is <c>NeoSubtreeDistribution</c>.
    ///
    /// <para><b>Absence is not zero.</b> A member with no <c>distribution</c>
    /// field is in the canonical <i>automatic</i> state and resolves through
    /// <see cref="NeoSubtreeDistribution.Automatic"/>, which answers
    /// <see cref="Packed"/> for most fixed-shape kinds. Reading absence as
    /// <see cref="Sparse"/> would silently claim every unset member keeps an
    /// independent row, so no reader may write <c>distribution ?? Sparse</c>,
    /// deserialize absence into the zero ordinal, or persist an automatic
    /// result back onto a member record.</para>
    /// </summary>
    public enum NeoSubtreeDistributionKind
    {
        Sparse = 0, Packed = 1
    }
    public enum NeoFunctionDispatchKind
    {
        Synchronous = 0, Asynchronous = 1
    }
    public enum NeoFunctionBodyKind
    {
        Code = 0, UI = 1
    }
    /// <summary>
    /// P97 §1.1 — whether the runtime runs a class function by itself. Auto
    /// runs it for every live instance and again whenever what it read changes.
    /// </summary>
    public enum NeoEffectKind
    {
        None = 0, Auto = 1, Debounce = 2, Throttle = 3
    }
    public enum NeoPropertyAccessorsKind
    {
        Get = 0, GetSet = 1, Set = 2, GetInit = 3, Init = 4
    }
    public enum NeoMemberPayloadKind
    {
        Full = 0, Partial = 1
    }
    public enum NeoListIndexKind
    {
        Bucket = 0, Unique = 1
    }
    public enum NeoColumnVisibilityKind
    {
        Visible = 0, Hidden = 1
    }
    public enum NeoColumnPinKind
    {
        None = 0, Leading = 1
    }
    public enum NeoColumnOverflowKind
    {
        Clip = 0, Wrap = 1
    }

    internal static class StrictRecordShapeEnums
    {
        internal static T ReadRequired<T>(JObject obj, string field, string context)
            where T : struct
        {
            JToken? token = obj[field];
            if (token is null)
            {
                throw new JsonSerializationException(
                    $"{context} is missing '{field}'.");
            }
            return Read<T>(token, field, context);
        }

        internal static T ReadDefaulted<T>(
            JObject obj,
            string field,
            string context,
            T defaultValue)
            where T : struct
        {
            JToken? token = obj[field];
            if (token is null)
                return defaultValue;
            if (token.Type == JTokenType.Null)
            {
                obj.Property(field)?.Remove();
                return defaultValue;
            }
            return Read<T>(token, field, context);
        }

        internal static void ValidateOptional<T>(JObject obj, string field, string context)
            where T : struct
        {
            JToken? token = obj[field];
            if (token is null)
                return;
            // canonical writers canonicalize an empty optional axis to omission, but
            // readers still fold historical/storage-boundary nulls into that
            // same default state (§7). Optional enum tokens preserve the
            // distinction long enough for validation; removing the token then
            // keeps both nullable and value-type DTO fields canonical.
            if (token.Type == JTokenType.Null)
            {
                obj.Property(field)?.Remove();
                return;
            }
            Read<T>(token, field, context);
        }

        private static T Read<T>(JToken token, string field, string context)
            where T : struct
        {
            if (token.Type != JTokenType.Integer)
            {
                throw new JsonSerializationException(
                    $"{context} field '{field}' must be a numeric enum ordinal.");
            }
            long ordinal = token.Value<long>();
            if (ordinal < int.MinValue || ordinal > int.MaxValue
                || !typeof(T).IsEnum
                || !System.Enum.IsDefined(typeof(T), (int)ordinal))
            {
                throw new JsonSerializationException(
                    $"{context} field '{field}' has unknown ordinal '{ordinal}'.");
            }
            return (T)System.Enum.ToObject(typeof(T), (int)ordinal);
        }
    }

    internal sealed class NeoResolvedMemberShape
    {
        private readonly object?[] chainResolvedValues =
            new object?[MemberChainResolvedFields.ResolutionFields.Count];
        private uint chainResolvedPresence;

        internal NeoMemberRequirementKind Requirement;
        internal NeoMemberMutabilityKind Mutability;
        internal NeoMemberModifierKind Modifier;
        internal NeoMemberAccessKind Access;
        internal NeoMemberStorage Storage;
        internal NeoStringFormatKind Format;
        internal NeoMemberSearchByKind SearchBy;
        internal NeoDictionaryKeyKind DictionaryKeyKind;
        internal NeoListKind ListKind;
        internal NeoMemberPayloadKind Payload;
        internal NeoMemberSelectionKind Selection;
        internal NeoFunctionDispatchKind Dispatch;
        internal NeoFunctionBodyKind BodyMode;
        /// <summary>P97 §1.4 — the nearest explicit <c>effect</c> on the member chain.</summary>
        internal NeoEffectKind Effect;
        internal NSFunctionMember? EffectSource;
        /// <summary>
        /// P76 §1 rule 1 — the nearest explicit <c>distribution</c> on the
        /// effective member chain. Nullable on purpose, and the only enum axis
        /// here that is: every other axis has a canonical default the chain
        /// bottoms out in, while an absent distribution resolves from the
        /// member's own kind and settings instead. Collapsing it to
        /// <see cref="NeoSubtreeDistributionKind.Sparse"/> at this layer would
        /// discard exactly the distinction the wire preserves.
        /// </summary>
        internal NeoSubtreeDistributionKind? Distribution;

        internal void CopyChainResolvedValuesFrom(NeoResolvedMemberShape inherited)
        {
            Array.Copy(
                inherited.chainResolvedValues,
                chainResolvedValues,
                chainResolvedValues.Length);
            chainResolvedPresence = inherited.chainResolvedPresence;
        }

        internal void SetChainResolvedValue(int index, object value)
        {
            chainResolvedValues[index] = value;
            chainResolvedPresence |= 1u << index;
        }

        internal void ClearChainResolvedValue(int index)
        {
            chainResolvedValues[index] = null;
            chainResolvedPresence &= ~(1u << index);
        }

        internal bool TryGetChainResolvedValue(int index, out object? value)
        {
            if ((chainResolvedPresence & (1u << index)) == 0)
            {
                value = null;
                return false;
            }
            value = chainResolvedValues[index];
            return true;
        }

        internal T? GetChainResolvedValue<T>(string field)
            where T : class
        {
            int index = MemberChainResolvedFields.IndexOf(field);
            return index >= 0
                && TryGetChainResolvedValue(index, out object? value)
                    ? value as T
                    : null;
        }

        internal void SetChainResolvedValue(string field, object? value)
        {
            int index = MemberChainResolvedFields.IndexOf(field);
            if (index < 0)
                return;
            if (value is null)
            {
                ClearChainResolvedValue(index);
            }
            else
            {
                SetChainResolvedValue(index, value);
            }
        }

        internal NeoResolvedMemberShape Clone()
        {
            var clone = new NeoResolvedMemberShape
            {
                Requirement = Requirement,
                Mutability = Mutability,
                Modifier = Modifier,
                Access = Access,
                Storage = Storage,
                Format = Format,
                SearchBy = SearchBy,
                DictionaryKeyKind = DictionaryKeyKind,
                ListKind = ListKind,
                Payload = Payload,
                Selection = Selection,
                Dispatch = Dispatch,
                BodyMode = BodyMode,
                Effect = Effect,
                EffectSource = EffectSource,
                Distribution = Distribution,
            };
            clone.CopyChainResolvedValuesFrom(this);
            return clone;
        }
    }

    /// <summary>
    /// Central projection for the TS-side
    /// <c>CHAIN_RESOLVED_OPTIONAL_MEMBER_FIELDS</c> contract. The first 18
    /// entries intentionally mirror that list exactly. Resolution also includes
    /// server-compiled companions coupled to authored code/body clears, the
    /// lookup collection target, and the per-kind identity extras (entry
    /// member, key enum, class, enum) that a sparse override omits and the TS
    /// resolver merges from the chain.
    /// </summary>
    internal static class MemberChainResolvedFields
    {
        internal static readonly IReadOnlyList<string> CanonicalFields = new[]
        {
            "defaultValue",
            "storageKey",
            "minValue",
            "maxValue",
            "decimalPoints",
            "indexes",
            "columnSettings",
            "schemaKeyOrder",
            "classArguments",
            "collectionValueId",
            "declaredTypeInfo",
            "targetTypeInfo",
            "valueTypeInfo",
            "dialogueGroupId",
            "code",
            "setterCode",
            "templateId",
            "uiAction",
        };

        internal static readonly IReadOnlyList<string> ResolutionFields = new[]
        {
            "defaultValue",
            "storageKey",
            "minValue",
            "maxValue",
            "decimalPoints",
            "indexes",
            "columnSettings",
            "schemaKeyOrder",
            "classArguments",
            "collectionValueId",
            "declaredTypeInfo",
            "targetTypeInfo",
            "valueTypeInfo",
            "dialogueGroupId",
            "code",
            "setterCode",
            "templateId",
            "uiAction",
            "getter",
            "setter",
            "action",
            "collectionMemberId",
            "entryMemberId",
            "keyEnumId",
            "keyMemberId",
            "classId",
            "interfaceId",
            "interfaceArguments",
            "enumId",
            "textVariables",
        };

        private static readonly Dictionary<string, int> indexes = BuildIndexes();

        internal static int IndexOf(string field) =>
            indexes.TryGetValue(field, out int index) ? index : -1;

        internal static void Apply(
            Member member,
            NeoResolvedMemberShape inherited,
            NeoResolvedMemberShape resolved)
        {
            resolved.CopyChainResolvedValuesFrom(inherited);
            // P113 §2.1. An override that narrows to the other arm replaces
            // the inherited arm instead of carrying both ids.
            if (DeclaresValue(member, "classId"))
            {
                resolved.ClearChainResolvedValue(IndexOf("interfaceId"));
                resolved.ClearChainResolvedValue(IndexOf("interfaceArguments"));
            }
            if (DeclaresValue(member, "interfaceId"))
            {
                resolved.ClearChainResolvedValue(IndexOf("classId"));
                resolved.ClearChainResolvedValue(IndexOf("classArguments"));
                resolved.ClearChainResolvedValue(IndexOf("schemaKeyOrder"));
            }
            for (int index = 0; index < ResolutionFields.Count; index++)
            {
                string field = ResolutionFields[index];
                if (!member.DeclaresWireField(field)
                    || !member.TryReadOriginalChainResolvedField(field, out object? value))
                {
                    continue;
                }
                // A null default carrier declares no local default; keep the inherited one.
                if (field == "defaultValue" && value is null)
                    continue;
                if (value is null)
                {
                    resolved.ClearChainResolvedValue(index);
                }
                else
                {
                    resolved.SetChainResolvedValue(index, value);
                }
            }

            // TS resolveMember couples authored clears to their compiled IR.
            if (IsDeclaredNull(member, "code"))
            {
                resolved.ClearChainResolvedValue(IndexOf("getter"));
                if (!member.DeclaresWireField("action"))
                {
                    resolved.ClearChainResolvedValue(IndexOf("action"));
                }
            }
            if (IsDeclaredNull(member, "setterCode"))
            {
                resolved.ClearChainResolvedValue(IndexOf("setter"));
            }
            if (IsDeclaredNull(member, "uiAction")
                && !member.DeclaresWireField("action"))
            {
                resolved.ClearChainResolvedValue(IndexOf("action"));
            }
        }

        internal static void Materialize(Member member, NeoResolvedMemberShape resolved)
        {
            for (int index = 0; index < ResolutionFields.Count; index++)
            {
                resolved.TryGetChainResolvedValue(index, out object? value);
                string field = ResolutionFields[index];
                if (Access(member, field, ref value, write: true))
                    member.RecordMaterializedChainResolvedField(field, value);
            }
        }

        internal static bool TryRead(Member member, string field, out object? value)
        {
            value = null;
            return Access(member, field, ref value, write: false);
        }

        internal static bool TryWrite(Member member, string field, object? value) =>
            Access(member, field, ref value, write: true);

        // Keep reads and writes on the same typed field, including sparse nulls.
        private static bool Transfer<T>(ref T field, ref object? value, bool write)
        {
            if (write)
                field = (T)value!;
            else
                value = field;
            return true;
        }

        private static bool Access(Member member, string field, ref object? value, bool write)
        {
            switch (field)
            {
                case "defaultValue":
                    if (write)
                        member.ChainDefault = (MemberValueBase?)value;
                    value = member.ChainDefault;
                    return true;
                // InheritSignatureField records these sparse overrides separately
                // from ResolutionFields. Restore them before resolving the next base.
                case "argumentTypes" when member is DelegateMember row:
                    return Transfer(ref row.argumentTypes, ref value, write);
                case "argumentTypes" when member is ActionMember row:
                    return Transfer(ref row.argumentTypes, ref value, write);
                case "returnTypeInfo" when member is DelegateMember row:
                    return Transfer(ref row.returnTypeInfo, ref value, write);
                case "storageKey":
                    return Transfer(ref member.storageKey, ref value, write);
                case "collectionValueId" when member is LookupMember lookup:
                    if (write)
                        lookup.collectionValueId = (string?)value;
                    else
                        value = lookup.collectionValueId;
                    return true;
                case "action" when member is NSFunctionMember row:
                    return Transfer(ref row.action, ref value, write);
                case "classArguments" when member is ClassMember row:
                    return Transfer(ref row.classArguments, ref value, write);
                case "classId" when member is ClassMember row:
                    return Transfer(ref row.ChainClassId, ref value, write);
                case "code" when member is NSFunctionMember row:
                    return Transfer(ref row.code, ref value, write);
                case "code" when member is NSPropertyMember row:
                    return Transfer(ref row.code, ref value, write);
                case "collectionMemberId" when member is LookupMember row:
                    return Transfer(ref row.collectionMemberId, ref value, write);
                case "columnSettings" when member is ListMember row:
                    return Transfer(ref row.columnSettings, ref value, write);
                case "decimalPoints" when member is DecimalMember row:
                    return Transfer(ref row.decimalPoints, ref value, write);
                case "decimalPoints" when member is FloatMember row:
                    return Transfer(ref row.decimalPoints, ref value, write);
                case "declaredTypeInfo" when member is LookupMember row:
                    return Transfer(ref row.declaredTypeInfo, ref value, write);
                case "dialogueGroupId" when member is DialogueLookupMember row:
                    return Transfer(ref row.dialogueGroupId, ref value, write);
                case "entryMemberId" when member is DictionaryMember row:
                    return Transfer(ref row.entryMemberId, ref value, write);
                case "entryMemberId" when member is ListMember row:
                    return Transfer(ref row.entryMemberId, ref value, write);
                case "enumId" when member is EnumMember row:
                    return Transfer(ref row.enumId, ref value, write);
                case "getter" when member is NSPropertyMember row:
                    return Transfer(ref row.getter, ref value, write);
                case "indexes" when member is ListMember row:
                    return Transfer(ref row.indexes, ref value, write);
                case "interfaceArguments" when member is ClassMember row:
                    return Transfer(ref row.interfaceArguments, ref value, write);
                case "interfaceId" when member is ClassMember row:
                    return Transfer(ref row.ChainInterfaceId, ref value, write);
                case "keyEnumId" when member is DictionaryMember row:
                    return Transfer(ref row.keyEnumId, ref value, write);
                case "keyMemberId" when member is DictionaryMember row:
                    return Transfer(ref row.keyMemberId, ref value, write);
                case "maxValue" when member is DecimalMember row:
                    return Transfer(ref row.maxValue, ref value, write);
                case "maxValue" when member is FloatMember row:
                    return Transfer(ref row.maxValue, ref value, write);
                case "maxValue" when member is IntMember row:
                    return Transfer(ref row.maxValue, ref value, write);
                case "minValue" when member is DecimalMember row:
                    return Transfer(ref row.minValue, ref value, write);
                case "minValue" when member is FloatMember row:
                    return Transfer(ref row.minValue, ref value, write);
                case "minValue" when member is IntMember row:
                    return Transfer(ref row.minValue, ref value, write);
                case "schemaKeyOrder" when member is ClassMember row:
                    return Transfer(ref row.schemaKeyOrder, ref value, write);
                case "setter" when member is NSPropertyMember row:
                    return Transfer(ref row.setter, ref value, write);
                case "setterCode" when member is NSPropertyMember row:
                    return Transfer(ref row.setterCode, ref value, write);
                case "targetTypeInfo" when member is VariantMember row:
                    return Transfer(ref row.targetTypeInfo, ref value, write);
                case "templateId" when member is AudioMember row:
                    return Transfer(ref row.templateId, ref value, write);
                case "templateId" when member is SpriteMember row:
                    return Transfer(ref row.templateId, ref value, write);
                case "uiAction" when member is NSFunctionMember row:
                    return Transfer(ref row.uiAction, ref value, write);
                case "valueTypeInfo" when member is VariantMember row:
                    return Transfer(ref row.valueTypeInfo, ref value, write);
                case "textVariables" when member is StringMember row:
                    return Transfer(ref row.textVariables, ref value, write);
                default:
                    return false;
            }
        }

        private static bool DeclaresValue(Member member, string field) =>
            member.DeclaresWireField(field)
            && member.TryReadOriginalChainResolvedField(field, out object? value)
            && value is not null;

        private static bool IsDeclaredNull(Member member, string field) =>
            member.DeclaresWireField(field)
            && member.TryReadOriginalChainResolvedField(field, out object? value)
            && value is null;

        private static Dictionary<string, int> BuildIndexes()
        {
            var result = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int index = 0; index < ResolutionFields.Count; index++)
            {
                result.Add(ResolutionFields[index], index);
            }
            return result;
        }
    }

    internal static class NeoMemberShapeResolution
    {
        internal static void ResolveAll(IReadOnlyDictionary<string, Member> members)
        {
            // Restore each sparse wire row before rebuilding the resolved
            // projection. Runtime consumers historically read these DTO
            // fields directly, so the final pass materializes only the
            // centralized chain-resolved fields while retaining their
            // original has-own metadata for validation and serialization.
            foreach (Member member in members.Values)
            {
                member.PrepareChainResolvedFields();
                member.resolvedShape = null;
            }

            foreach (Member member in members.Values)
            {
                Resolve(member, members);
            }
        }

        private static NeoResolvedMemberShape Resolve(
            Member member,
            IReadOnlyDictionary<string, Member> members)
        {
            if (member.resolvedShape is not null)
                return member.resolvedShape;

            // Walk iteratively so a corrupt export cannot turn a long override
            // chain into a CLR stack overflow. Cached ancestors keep total work
            // linear in the member count for a valid graph.
            var chain = new List<Member>();
            var chainIds = new HashSet<string>();
            NeoResolvedMemberShape inherited = Defaults();
            Member? current = member;
            while (current is not null && current.resolvedShape is null)
            {
                // Inheritance validation reports the cycle separately. Defaults
                // keep this pre-validation projection bounded.
                if (!chainIds.Add(current.id))
                    break;
                chain.Add(current);
                if (string.IsNullOrEmpty(current.extendsMemberId)
                    || !members.TryGetValue(current.extendsMemberId!, out var parent))
                {
                    current = null;
                    break;
                }
                current = parent;
            }
            if (current?.resolvedShape is not null)
            {
                inherited = current.resolvedShape;
            }

            for (int index = chain.Count - 1; index >= 0; index--)
            {
                Member resolved = chain[index];
                resolved.resolvedShape = Apply(resolved, inherited);
                MemberChainResolvedFields.Materialize(resolved, resolved.resolvedShape);
                if (resolved is DelegateMember callable && current is DelegateMember parentDelegate)
                {
                    callable.argumentTypes ??= callable.InheritSignatureField(nameof(callable.argumentTypes), parentDelegate.argumentTypes);
                    callable.returnTypeInfo ??= callable.InheritSignatureField(nameof(callable.returnTypeInfo), parentDelegate.returnTypeInfo);
                }
                else if (resolved is ActionMember action && current is ActionMember parentAction)
                    action.argumentTypes ??= action.InheritSignatureField(nameof(action.argumentTypes), parentAction.argumentTypes);
                current = resolved;
                inherited = resolved.resolvedShape;
            }
            return member.resolvedShape ?? Defaults();
        }

        private static NeoResolvedMemberShape Apply(
            Member member,
            NeoResolvedMemberShape inherited)
        {
            bool genericReset = member is GenericMember;
            var resolved = new NeoResolvedMemberShape
            {
                Requirement = member.DeclaredRequirement
                    ?? (genericReset
                        ? NeoMemberRequirementKind.Optional
                        : inherited.Requirement),
                // Access and mutability are declaration-local projections in
                // the TS resolver. Unlike the other sparse override axes,
                // absence resets them to their canonical default.
                Mutability = member.DeclaredMutability ?? NeoMemberMutabilityKind.Mutable,
                Modifier = member.DeclaredModifier ?? inherited.Modifier,
                Access = member.DeclaredAccess ?? NeoMemberAccessKind.Public,
                // Storage is nullable on the DTO so absent can inherit while
                // an explicit ordinal zero stops the override-member chain.
                Storage = member.DeclaredStorage ?? inherited.Storage,
                Format = (member as StringMember)?.DeclaredFormat ?? inherited.Format,
                SearchBy = (member as StringMember)?.DeclaredSearchBy ?? inherited.SearchBy,
                DictionaryKeyKind = (member as DictionaryMember)?.DeclaredKeyKind
                    ?? inherited.DictionaryKeyKind,
                ListKind = (member as ListMember)?.DeclaredListKind ?? inherited.ListKind,
                Payload = member switch
                {
                    ClassMember classMember => classMember.DeclaredPayload ?? inherited.Payload,
                    GenericMember genericMember => genericMember.DeclaredPayload ?? inherited.Payload,
                    _ => inherited.Payload,
                },
                Selection = member switch
                {
                    EnumMember enumMember => enumMember.DeclaredSelection ?? inherited.Selection,
                    LookupMember lookupMember => lookupMember.DeclaredSelection ?? inherited.Selection,
                    DialogueLookupMember dialogueMember => dialogueMember.DeclaredSelection ?? inherited.Selection,
                    _ => inherited.Selection,
                },
                Dispatch = member switch
                {
                    FunctionMember function => function.DeclaredDispatch ?? inherited.Dispatch,
                    NSFunctionMember function => function.DeclaredDispatch ?? inherited.Dispatch,
                    _ => inherited.Dispatch,
                },
                BodyMode = (member as NSFunctionMember)?.DeclaredBodyMode ?? inherited.BodyMode,
                EffectSource = member is NSFunctionMember { DeclaredEffect: not null } schedule ? schedule : inherited.EffectSource,
                Effect = member switch
                {
                    FunctionMember function => function.DeclaredEffect ?? inherited.Effect,
                    NSFunctionMember function => function.DeclaredEffect ?? inherited.Effect,
                    _ => inherited.Effect,
                },
                // P76 §1 rule 1. Absence inherits; it never resolves to an
                // ordinal here, so an explicit `.Sparse` override of an
                // automatically-Packed member stays distinguishable from a
                // member that simply declares nothing.
                Distribution = member.DeclaredDistribution ?? inherited.Distribution,
            };
            MemberChainResolvedFields.Apply(member, inherited, resolved);
            return resolved;
        }

        private static NeoResolvedMemberShape Defaults() => new NeoResolvedMemberShape
        {
            Requirement = NeoMemberRequirementKind.Optional,
            Mutability = NeoMemberMutabilityKind.Mutable,
            Modifier = NeoMemberModifierKind.Virtual,
            Access = NeoMemberAccessKind.Public,
            Storage = NeoMemberStorage.Inherit,
            Format = NeoStringFormatKind.Localized,
            SearchBy = NeoMemberSearchByKind.None,
            DictionaryKeyKind = NeoDictionaryKeyKind.String,
            ListKind = NeoListKind.Ordered,
            Payload = NeoMemberPayloadKind.Full,
            Selection = NeoMemberSelectionKind.Single,
            Dispatch = NeoFunctionDispatchKind.Synchronous,
            BodyMode = NeoFunctionBodyKind.Code,
            Effect = NeoEffectKind.None,
            // No default: an empty chain is automatic, not Sparse.
            Distribution = null,
        };
    }
}
