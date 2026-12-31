// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NeoCompose.Runtime.Json
{
    /// <summary>
    /// Abstract base for the TS-side <c>IMember&lt;TType, TValue&gt;</c>
    /// discriminated union. One concrete variant per
    /// <see cref="MemberKind"/> — collapse every per-kind field into
    /// its own subclass instead of a bag-of-fields class. Newtonsoft
    /// dispatches on the numeric <see cref="kind"/> via
    /// {@link MemberConverter}.
    ///
    /// Common fields (id, name, timestamps, etc.) live here; per-kind
    /// extras (`classId`, `enumId`, `entryMemberId`, etc.) live
    /// on the concrete subclass that needs them. <c>defaultValue</c>
    /// lives on the typed <see cref="Member{TValue}"/> intermediate
    /// — typed access is per concrete subclass via <c>TValue</c>.
    /// </summary>
    [JsonConverter(typeof(MemberConverter))]
    public abstract class Member
    {
        public string id = null!;
        public string projectId = null!;
        public string name = null!;
        public MemberKind kind;
        /// <summary>Absent resolves through the override chain, then to Optional.</summary>
        [JsonProperty("requirement", NullValueHandling = NullValueHandling.Ignore)]
        private NeoMemberRequirementKind? requirement;
        /// <summary>Declaration-local. Absent means Mutable.</summary>
        [JsonProperty("mutability", NullValueHandling = NullValueHandling.Ignore)]
        private NeoMemberMutabilityKind? mutability;
        /// <summary>Absent resolves through the override chain, then to Virtual.</summary>
        [JsonProperty("modifier", NullValueHandling = NullValueHandling.Ignore)]
        private NeoMemberModifierKind? modifier;
        /// <summary>
        /// Declaration-local access projection. Absent means Public.
        /// </summary>
        [JsonProperty("access", NullValueHandling = NullValueHandling.Ignore)]
        private NeoMemberAccessKind? access;
        /// <summary>
        /// P127 §5. Declaration-local accessor access on an NSProperty row or
        /// an auto-property field member. Absent means <see cref="Access"/>.
        /// </summary>
        [JsonProperty("getterAccess", NullValueHandling = NullValueHandling.Ignore)]
        private NeoMemberAccessKind? getterAccess;
        [JsonProperty("setterAccess", NullValueHandling = NullValueHandling.Ignore)]
        private NeoMemberAccessKind? setterAccess;
        /// <summary>
        /// P127 §5. The interface member this class member implements
        /// explicitly, through one construction. Declaration-local.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public ExplicitInterfaceImplementation? explicitImplementation;
        /// <summary>P127 §5. Declaration-local on field members. Absent means Field.</summary>
        [JsonProperty("declarationForm", NullValueHandling = NullValueHandling.Ignore)]
        private NeoMemberDeclarationFormKind? declarationForm;
        /// <summary>
        /// P127 §5. Declaration-local. On an NSProperty row, its accessors
        /// (see <see cref="NSPropertyMember.Accessors"/>); on an auto-property
        /// field member, <c>Get</c>, <c>GetSet</c> or <c>GetInit</c>.
        /// </summary>
        [JsonProperty("accessors", NullValueHandling = NullValueHandling.Ignore)]
        private NeoPropertyAccessorsKind? accessors;
        /// <summary>
        /// When set, this member is an *override* of the referenced
        /// member. Most other fields may be absent on overrides;
        /// missing fields resolve from the inherited member via the
        /// chain. Optional on the TS side.
        /// </summary>
        public string? extendsMemberId;
        /// <summary>
        /// Optional value id pointing to this member's stored value.
        /// Mirrors TS-side <c>valueId?</c>. Unset for template-only
        /// members (e.g., a List's entryMember is a template, not
        /// itself a stored value).
        /// </summary>
        public string? valueId;
        /// <summary>
        /// Storage class override. Absence inherits through the override
        /// member chain. A present zero stops that chain and selects placement-
        /// parent inheritance.
        /// </summary>
        [JsonProperty("storage", NullValueHandling = NullValueHandling.Ignore)]
        private NeoMemberStorage? storage;
        /// <summary>
        /// P76 §1 — how this member's materialized value is distributed across
        /// storage rows. Absence is the canonical <i>automatic</i> state: it
        /// inherits through the override chain and, when the whole chain is
        /// absent, resolves from the effective concrete kind and settings
        /// (<see cref="NeoSubtreeDistribution"/>). It is NOT a synonym for
        /// <see cref="NeoSubtreeDistributionKind.Sparse"/>, so absence must
        /// survive the wire: the field serializes only when present, and an
        /// explicit ordinal zero stays distinguishable from having said
        /// nothing.
        /// </summary>
        [JsonProperty("distribution", NullValueHandling = NullValueHandling.Ignore)]
        private NeoSubtreeDistributionKind? distribution;
        /// <summary>
        /// Storage-partition declaration
        /// (specs/list-member-and-tilegrid-scaling.md §6): values created
        /// under this member are stamped with the resolved partition key
        /// (<see cref="MemberValue.mapKey"/>). The declaration may inherit,
        /// name a fixed partition, or use <c>$parent</c>; runtime-created
        /// constructor/static rows resolve it at their placement boundary.
        /// </summary>
        public string? storageKey;

        internal virtual MemberValueBase? ChainDefault
        {
            get => null;
            set => throw new System.InvalidOperationException("This member has no typed default.");
        }

        public NeoTimestamp createdAt;
        public NeoTimestamp updatedAt;

        /// <summary>
        /// Runtime-only identity of a substituted generic slot. Wire member
        /// ids remain anchored to the slot declaration, but two closed
        /// bindings can carry different kinds/defaults and therefore cannot
        /// share a declaration-default node or synthetic value row.
        /// </summary>
        [JsonIgnore]
        internal string? substitutedDeclarationIdentity;

        /// <summary>
        /// Runtime-only: the environment this member was read in, when its
        /// type names its owner's params in a place substitution leaves them
        /// (<c>Box&lt;List&lt;T&gt;&gt;</c> or <c>List&lt;T&gt;</c> in a
        /// <c>Hold&lt;T&gt;</c>). The row placed in it reads those params
        /// through it, as the server walk's <c>ownerEnv</c>. See
        /// <see cref="NeoGenericResolution.SlotRowEnv"/>.
        /// </summary>
        [JsonIgnore]
        internal IReadOnlyDictionary<string, NeoGenericEnvEntry>? ownerEnvironment;

        // NeoGenericResolution.ReadsOwnerParams, memoized under the schema
        // resolution it was computed in.
        [JsonIgnore]
        internal bool readsOwnerParams;

        [JsonIgnore]
        internal object? readsOwnerParamsResolution;

        // NeoTypeSources.DefaultRootTypeSource, memoized under the schema
        // resolution it was computed in.
        [JsonIgnore]
        internal NeoTypeSource? defaultRootTypeSource;

        [JsonIgnore]
        internal object? defaultRootTypeSourceResolution;

        // NeoTypeSources.DeclaredMemberType, memoized under the schema
        // resolution it was computed in.
        [JsonIgnore]
        internal NeoTypeSources.DeclaredType? declaredType;

        // Runtime projection used by class references and grid layer settings.
        // Explicit child bindings win; absent children read declaration defaults.
        [JsonIgnore]
        internal bool useDeclarationDefaults;

        [JsonIgnore]
        internal string RuntimeDeclarationIdentity =>
            substitutedDeclarationIdentity ?? id;

        [JsonIgnore]
        internal NeoResolvedMemberShape? resolvedShape;

        [JsonIgnore]
        private HashSet<string>? declaredWireFields;

        [JsonIgnore]
        private Dictionary<string, object?>? originalChainResolvedFields;

        [JsonIgnore]
        private Dictionary<string, object?>? materializedChainResolvedFields;

        // Set on a shallow clone and its source while they share the
        // resolution metadata above, so whichever writes first copies it.
        [JsonIgnore]
        private bool sharesResolutionMetadata;

        [JsonIgnore]
        private string? initializerFrameLabel;

        // The name the label was built from: a substituted clone renames.
        [JsonIgnore]
        private string? initializerFrameLabelName;

        /// <summary>The construction frame label this member's initializer runs under.</summary>
        internal string InitializerFrameLabel
        {
            get
            {
                if (!ReferenceEquals(initializerFrameLabelName, name))
                {
                    initializerFrameLabel = $"{name} initializer";
                    initializerFrameLabelName = name;
                }
                return initializerFrameLabel!;
            }
        }

        internal void RecordDeclaredWireFields(IEnumerable<JProperty> properties)
        {
            OwnResolutionMetadata();
            declaredWireFields = new HashSet<string>(StringComparer.Ordinal);
            foreach (JProperty property in properties)
            {
                declaredWireFields.Add(property.Name);
            }
        }

        internal void PrepareChainResolvedFields()
        {
            OwnResolutionMetadata();
            if (originalChainResolvedFields is not null)
            {
                if (materializedChainResolvedFields is not null)
                {
                    foreach (var pair in materializedChainResolvedFields)
                    {
                        if (!MemberChainResolvedFields.TryRead(this, pair.Key, out object? current)
                            || Equals(current, pair.Value))
                        {
                            continue;
                        }
                        originalChainResolvedFields[pair.Key] = current;
                        if (current is not null || !string.IsNullOrEmpty(extendsMemberId))
                        {
                            declaredWireFields!.Add(pair.Key);
                        }
                        else
                        {
                            declaredWireFields!.Remove(pair.Key);
                        }
                    }
                }
                foreach (var pair in originalChainResolvedFields)
                {
                    MemberChainResolvedFields.TryWrite(this, pair.Key, pair.Value);
                }
                materializedChainResolvedFields = null;
                return;
            }

            bool inferDeclarations = declaredWireFields is null;
            declaredWireFields ??= new HashSet<string>(StringComparer.Ordinal);
            originalChainResolvedFields = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (string field in MemberChainResolvedFields.ResolutionFields)
            {
                if (!MemberChainResolvedFields.TryRead(this, field, out object? value))
                {
                    continue;
                }
                originalChainResolvedFields[field] = value;
                if (inferDeclarations && value is not null)
                {
                    declaredWireFields.Add(field);
                }
            }
            if (inferDeclarations
                && this is LookupMember lookup
                && lookup.CollectionValueIdWasAssigned)
            {
                declaredWireFields.Add("collectionValueId");
            }
        }

        internal bool DeclaresWireField(string field)
        {
            if (declaredWireFields is not null)
            {
                return declaredWireFields.Contains(field);
            }
            if (field == "collectionValueId"
                && this is LookupMember lookup
                && lookup.CollectionValueIdWasAssigned)
            {
                return true;
            }
            return MemberChainResolvedFields.TryRead(this, field, out object? value)
                && value is not null;
        }

        internal bool TryReadOriginalChainResolvedField(
            string field,
            out object? value)
        {
            if (originalChainResolvedFields is not null)
            {
                return originalChainResolvedFields.TryGetValue(field, out value);
            }
            return MemberChainResolvedFields.TryRead(this, field, out value);
        }

        internal void RecordMaterializedChainResolvedField(string field, object? value)
        {
            OwnResolutionMetadata();
            materializedChainResolvedFields ??=
                new Dictionary<string, object?>(StringComparer.Ordinal);
            materializedChainResolvedFields[field] = value;
        }

        // Only a sparse callable override needs these fields projected. Keep its
        // original wire shape so resolving again can pick up a changed base.
        internal T InheritSignatureField<T>(string field, T inherited)
        {
            OwnResolutionMetadata();
            originalChainResolvedFields!.TryAdd(field, null);
            RecordMaterializedChainResolvedField(field, inherited);
            return inherited;
        }

        protected bool ShouldSerializeSignatureField(string field) =>
            materializedChainResolvedFields?.ContainsKey(field) != true || DeclaresWireField(field);

        private bool ShouldSerializeChainResolvedField(string field)
        {
            if (!DeclaresWireField(field))
                return false;
            TryReadOriginalChainResolvedField(field, out object? value);
            return value is not null || !string.IsNullOrEmpty(extendsMemberId);
        }

        /// <summary>Whether this record states a default instead of reading its base's.</summary>
        internal bool DeclaresDefaultValue =>
            DeclaresWireField("defaultValue")
            && TryReadOriginalChainResolvedField("defaultValue", out object? declarationDefault)
            && declarationDefault is not null;

        internal void ClearInheritedDefault()
        {
            ChainDefault = null;
            RecordMaterializedChainResolvedField("defaultValue", null);
            resolvedShape?.SetChainResolvedValue("defaultValue", null);
        }

        public bool ShouldSerializedefaultValue() => DeclaresDefaultValue;
        public bool ShouldSerializestorageKey() => ShouldSerializeChainResolvedField("storageKey");
        public bool ShouldSerializeminValue() => ShouldSerializeChainResolvedField("minValue");
        public bool ShouldSerializemaxValue() => ShouldSerializeChainResolvedField("maxValue");
        public bool ShouldSerializedecimalPoints() => ShouldSerializeChainResolvedField("decimalPoints");
        public bool ShouldSerializeindexes() => ShouldSerializeChainResolvedField("indexes");
        public bool ShouldSerializecolumnSettings() => ShouldSerializeChainResolvedField("columnSettings");
        public bool ShouldSerializeschemaKeyOrder() => ShouldSerializeChainResolvedField("schemaKeyOrder");
        public bool ShouldSerializeclassArguments() => ShouldSerializeChainResolvedField("classArguments");
        public bool ShouldSerializecollectionMemberId() => ShouldSerializeChainResolvedField("collectionMemberId");
        public bool ShouldSerializecollectionValueId() => ShouldSerializeChainResolvedField("collectionValueId");
        public bool ShouldSerializedeclaredTypeInfo() => ShouldSerializeChainResolvedField("declaredTypeInfo");
        public bool ShouldSerializetargetTypeInfo() => ShouldSerializeChainResolvedField("targetTypeInfo");
        public bool ShouldSerializevalueTypeInfo() => ShouldSerializeChainResolvedField("valueTypeInfo");
        public bool ShouldSerializedialogueGroupId() => ShouldSerializeChainResolvedField("dialogueGroupId");
        public bool ShouldSerializecode() => ShouldSerializeChainResolvedField("code");
        public bool ShouldSerializesetterCode() => ShouldSerializeChainResolvedField("setterCode");
        public bool ShouldSerializetemplateId() => ShouldSerializeChainResolvedField("templateId");
        public bool ShouldSerializeuiAction() => ShouldSerializeChainResolvedField("uiAction");
        public bool ShouldSerializegetter() => ShouldSerializeChainResolvedField("getter");
        public bool ShouldSerializesetter() => ShouldSerializeChainResolvedField("setter");
        public bool ShouldSerializeaction() => ShouldSerializeChainResolvedField("action");
        public bool ShouldSerializeentryMemberId() => ShouldSerializeChainResolvedField("entryMemberId");
        public bool ShouldSerializekeyMemberId() => ShouldSerializeChainResolvedField("keyMemberId");
        public bool ShouldSerializekeyEnumId() => ShouldSerializeChainResolvedField("keyEnumId");
        public bool ShouldSerializeclassId() => ShouldSerializeChainResolvedField("classId");
        public bool ShouldSerializeinterfaceId() => ShouldSerializeChainResolvedField("interfaceId");
        public bool ShouldSerializeinterfaceArguments() => ShouldSerializeChainResolvedField("interfaceArguments");
        public bool ShouldSerializeenumId() => ShouldSerializeChainResolvedField("enumId");
        public bool ShouldSerializetextVariables() => ShouldSerializeChainResolvedField("textVariables");

        /// <summary>The resolved requirement used by runtime consumers.</summary>
        [JsonIgnore]
        public NeoMemberRequirementKind Requirement
        {
            get => requirement ?? (resolvedShape is { } shape ? shape.Requirement : NeoMemberRequirementKind.Optional);
            set => DeclaredRequirement = value;
        }

        /// <summary>The declaration-local mutability used by runtime consumers.</summary>
        [JsonIgnore]
        public NeoMemberMutabilityKind Mutability
        {
            // Read on every schema member dispatch.
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => mutability ?? (resolvedShape is { } shape ? shape.Mutability : NeoMemberMutabilityKind.Mutable);
            set => DeclaredMutability = value;
        }

        /// <summary>The resolved modifier used by runtime consumers.</summary>
        [JsonIgnore]
        public NeoMemberModifierKind Modifier
        {
            get => modifier ?? (resolvedShape is { } shape ? shape.Modifier : NeoMemberModifierKind.Virtual);
            set => DeclaredModifier = value;
        }

        /// <summary>The declaration-local access used by runtime consumers.</summary>
        [JsonIgnore]
        public NeoMemberAccessKind Access
        {
            get => access ?? (resolvedShape is { } shape ? shape.Access : NeoMemberAccessKind.Public);
            set => DeclaredAccess = value;
        }

        /// <summary>P127 §5. The getter's access: its own when declared, else the member's.</summary>
        [JsonIgnore]
        public NeoMemberAccessKind GetterAccess
        {
            get => getterAccess ?? Access;
            set => getterAccess = value;
        }

        /// <summary>P127 §5. The setter's access: its own when declared, else the member's.</summary>
        [JsonIgnore]
        public NeoMemberAccessKind SetterAccess
        {
            get => setterAccess ?? Access;
            set => setterAccess = value;
        }

        [JsonIgnore]
        public NeoMemberDeclarationFormKind DeclarationForm
        {
            get => declarationForm ?? NeoMemberDeclarationFormKind.Field;
            set => declarationForm = value;
        }

        [JsonIgnore]
        internal NeoMemberAccessKind? DeclaredGetterAccess
        {
            get => getterAccess;
            set => getterAccess = value;
        }

        [JsonIgnore]
        internal NeoMemberAccessKind? DeclaredSetterAccess
        {
            get => setterAccess;
            set => setterAccess = value;
        }

        [JsonIgnore]
        internal NeoMemberDeclarationFormKind? DeclaredDeclarationForm
        {
            get => declarationForm;
            set => declarationForm = value;
        }

        /// <summary>The declaration-local <c>accessors</c>, absent when unset (P127 §5).</summary>
        [JsonIgnore]
        internal NeoPropertyAccessorsKind? DeclaredAccessors
        {
            get => accessors;
            set => accessors = value;
        }

        /// <summary>The resolved storage placement used by runtime consumers.</summary>
        [JsonIgnore]
        public NeoMemberStorage Storage
        {
            get => storage ?? (resolvedShape is { } shape ? shape.Storage : NeoMemberStorage.Inherit);
            set => DeclaredStorage = value;
        }

        /// <summary>
        /// P76 §1 — the <b>effective</b> subtree distribution: the nearest
        /// explicit setting on the resolved member chain, else the automatic
        /// result for this member's concrete kind and settings.
        ///
        /// <para>Nullable, and never defaulted: <c>null</c> means the kind owns
        /// no stored value at all (NSProperty, Function, Interface,
        /// NSFunction), or the member is an unsubstituted
        /// <see cref="MemberKind.Generic"/> slot — an open slot genuinely has
        /// no distribution until it is closed
        /// (<see cref="NeoGenericResolution.SubstituteMember"/> supplies the
        /// binding). Reading it as <c>?? Sparse</c> would claim every scalar
        /// keeps an independent row, which is the opposite of what the table
        /// says.</para>
        ///
        /// <para>Assigning writes the DECLARED field, exactly like
        /// <see cref="Storage"/>: the automatic result is derived on every
        /// read and is never persisted back onto the record.</para>
        /// </summary>
        [JsonIgnore]
        public NeoSubtreeDistributionKind? Distribution
        {
            get
            {
                NeoSubtreeDistributionKind? declared = ChainDeclaredDistribution;
                if (declared is not null)
                    return declared;
                if (kind == MemberKind.Generic)
                    return null;
                return NeoSubtreeDistribution
                    .Automatic(kind, DistributionFormat, DistributionSelection)
                    .Distribution;
            }
            set => DeclaredDistribution = value;
        }

        /// <summary>
        /// The nearest EXPLICIT <c>distribution</c> on this member's resolved
        /// chain, or null when the whole chain is absent. Distinct from
        /// <see cref="Distribution"/>, which folds absence into the automatic
        /// result — this one is what a writer or a generic substitution must
        /// carry forward, because propagating an automatic result would freeze
        /// a derived answer into a record.
        /// </summary>
        [JsonIgnore]
        internal NeoSubtreeDistributionKind? ChainDeclaredDistribution =>
            distribution ?? resolvedShape?.Distribution;

        /// <summary>
        /// The §1 table's <c>String</c> condition, read through the concrete
        /// member so an inherited format decides exactly as an own declaration
        /// would. Absent means Localized, which is why every non-String kind
        /// answers Localized here — the table only consults it for String.
        /// </summary>
        [JsonIgnore]
        private NeoStringFormatKind DistributionFormat =>
            this is StringMember stringMember
                ? stringMember.Format
                : NeoStringFormatKind.Localized;

        /// <summary>
        /// The §1 table's selection-cardinality condition. Absent means Single;
        /// the table consults it only for Lookup and DialogueLookup.
        /// </summary>
        [JsonIgnore]
        private NeoMemberSelectionKind DistributionSelection => this switch
        {
            EnumMember enumMember => enumMember.Selection,
            LookupMember lookupMember => lookupMember.Selection,
            DialogueLookupMember dialogueMember => dialogueMember.Selection,
            _ => NeoMemberSelectionKind.Single,
        };

        [JsonIgnore]
        internal NeoMemberRequirementKind? DeclaredRequirement
        {
            get => requirement;
            set
            {
                requirement = value;
                resolvedShape = null;
            }
        }

        [JsonIgnore]
        internal NeoMemberMutabilityKind? DeclaredMutability
        {
            get => mutability;
            set
            {
                mutability = value;
                resolvedShape = null;
            }
        }

        [JsonIgnore]
        internal NeoMemberModifierKind? DeclaredModifier
        {
            get => modifier;
            set
            {
                modifier = value;
                resolvedShape = null;
            }
        }

        [JsonIgnore]
        internal NeoMemberAccessKind? DeclaredAccess
        {
            get => access;
            set
            {
                access = value;
                resolvedShape = null;
            }
        }

        [JsonIgnore]
        internal NeoMemberStorage? DeclaredStorage
        {
            get => storage;
            set
            {
                storage = value;
                resolvedShape = null;
            }
        }

        [JsonIgnore]
        internal NeoSubtreeDistributionKind? DeclaredDistribution
        {
            get => distribution;
            set
            {
                distribution = value;
                resolvedShape = null;
            }
        }

        protected void InvalidateResolvedShape()
        {
            resolvedShape = null;
        }

        /// <summary>
        /// Shallow member-wise copy preserving the concrete subclass.
        /// Used by <c>NeoGenericResolution.SubstituteMember</c> to build
        /// the substituted record (binding's type + config with the generic
        /// slot's identity fields) without a serialize/deserialize round
        /// trip. Reference-typed config (e.g. <c>defaultValue</c>) remains
        /// shared, matching TS object-spread semantics. Resolution metadata is
        /// shared until either side writes it, and the writer copies it first,
        /// so changes to the substituted member cannot alter its source.
        /// </summary>
        internal Member ShallowClone()
        {
            // Most clones are read and dropped, so copying the metadata up
            // front was most of a clone's cost.
            sharesResolutionMetadata = true;
            var clone = (Member)MemberwiseClone();
            // A substituted clone's type can differ from its source's.
            clone.readsOwnerParamsResolution = null;
            clone.defaultRootTypeSourceResolution = null;
            clone.declaredType = null;
            return clone;
        }

        /// <summary>
        /// Copies the resolution metadata this member shares with a shallow
        /// clone or its source before the member writes any of it.
        /// </summary>
        private protected void OwnResolutionMetadata()
        {
            if (!sharesResolutionMetadata)
                return;
            sharesResolutionMetadata = false;
            resolvedShape = resolvedShape?.Clone();
            declaredWireFields = declaredWireFields is null
                ? null
                : new HashSet<string>(declaredWireFields, StringComparer.Ordinal);
            originalChainResolvedFields = originalChainResolvedFields is null
                ? null
                : new Dictionary<string, object?>(
                    originalChainResolvedFields,
                    StringComparer.Ordinal);
            materializedChainResolvedFields = materializedChainResolvedFields is null
                ? null
                : new Dictionary<string, object?>(
                    materializedChainResolvedFields,
                    StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// Typed member intermediate — mirrors TS-side
    /// <c>IMember&lt;TType, TValue&gt;</c>. Concrete subclasses
    /// extend this with the already-nullable <typeparamref name="TValue"/>
    /// matching the member's stored payload type — e.g.
    /// <c>BoolMember : Member&lt;bool?&gt;</c>. Hosts the typed
    /// <see cref="defaultValue"/> field, which the
    /// {@link MemberValueBaseConverter} resolves to the matching
    /// <see cref="MemberValueBase{TValue}"/> concrete via context
    /// dispatch (so a wire <c>{value: null}</c> on a typed member
    /// produces the typed concrete with <c>value = null</c> rather than
    /// the shape-dispatched <see cref="NullMemberValueBase"/>).
    /// </summary>
    public abstract class Member<TValue> : Member
    {
        /// <summary>
        /// Default value for the member. Optional on the TS side
        /// (<c>defaultValue?: IMemberValueBase&lt;TValue&gt;</c>).
        /// Strongly typed — accessing <c>.value</c> returns
        /// <typeparamref name="TValue"/>.
        /// </summary>
        public MemberValueBase<TValue>? defaultValue;

        internal override MemberValueBase? ChainDefault
        {
            get => defaultValue;
            set => defaultValue = value is null or MemberValueBase<TValue>
                ? (MemberValueBase<TValue>?)value
                : (MemberValueBase<TValue>)MemberValueFactory.ConvertDeclarationDefault(value, typeof(MemberValueBase<TValue>));
        }
    }

    /// <summary>
    /// Mirror of TS-side <c>TMemberNull</c>. <c>TValue</c> is
    /// <c>object?</c> — TS uses the literal <c>null</c> type which has
    /// no direct C# analog; <c>object?</c> with the implicit invariant
    /// "always null" is the practical equivalent.
    /// </summary>
    public sealed class NullMember : Member<object?>
    {
    }

    /// <summary>Mirror of TS-side <c>TMemberBool</c>.</summary>
    public sealed class BoolMember : Member<bool?>
    {
    }

    /// <summary>
    /// Mirror of TS-side <c>TMemberInt</c>. Stored as <c>double?</c>
    /// (parallel to <see cref="NumberMemberValueBase"/>) so Int and
    /// Float share the wire numeric shape. <see cref="minValue"/> and
    /// <see cref="maxValue"/> are <c>number?</c> on the TS side —
    /// nullable here so absence is distinguishable from "explicitly 0".
    /// </summary>
    public sealed class IntMember : Member<double?>
    {
        public float? minValue;
        public float? maxValue;
    }

    /// <summary>
    /// Mirror of TS-side <c>TMemberFloat</c>. All three constraint
    /// fields are <c>number?</c> on the wire — nullable here.
    /// <see cref="decimalPoints"/> as <c>null</c> means "no rounding";
    /// <c>0</c> would be "round to integer".
    /// </summary>
    public sealed class FloatMember : Member<double?>
    {
        public float? minValue;
        public float? maxValue;
        public int? decimalPoints;
    }

    /// <summary>Mirror of TS-side <c>TMemberString</c>.</summary>
    public sealed class StringMember : Member<string?>
    {
        [JsonProperty("format", NullValueHandling = NullValueHandling.Ignore)]
        private NeoStringFormatKind? format;
        /// <summary>
        /// Opts this String into the per-instance search projection.
        /// </summary>
        [JsonProperty("searchBy", NullValueHandling = NullValueHandling.Ignore)]
        private NeoMemberSearchByKind? searchBy;

        /// <summary>
        /// The variables a localized text read through this member fills,
        /// keyed by variable id; null when it declares none. Its texts hold
        /// only <c>{{neo-var:id}}</c> tokens. An override inherits its base's.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public TextVariableTable? textVariables;

        [JsonIgnore]
        public NeoStringFormatKind Format
        {
            get => format ?? (resolvedShape is { } shape ? shape.Format : NeoStringFormatKind.Localized);
            set => DeclaredFormat = value;
        }

        [JsonIgnore]
        public NeoMemberSearchByKind SearchBy
        {
            get => searchBy ?? (resolvedShape is { } shape ? shape.SearchBy : NeoMemberSearchByKind.None);
            set => DeclaredSearchBy = value;
        }

        [JsonIgnore]
        internal NeoStringFormatKind? DeclaredFormat
        {
            get => format;
            set
            {
                format = value;
                InvalidateResolvedShape();
            }
        }

        [JsonIgnore]
        internal NeoMemberSearchByKind? DeclaredSearchBy
        {
            get => searchBy;
            set
            {
                searchBy = value;
                InvalidateResolvedShape();
            }
        }
    }

    /// <summary>Mirror of TS-side <c>TMemberDictionary</c>.</summary>
    public sealed class DictionaryMember : Member<Dictionary<string, string>?>
    {
        public string entryMemberId = null!;

        /// <summary>
        /// Absent means free-text string keys. Enum stores option ids from
        /// <see cref="keyEnumId"/>. Value stores owned row ids of <see cref="keyMemberId"/>.
        /// </summary>
        [JsonProperty("keyKind", NullValueHandling = NullValueHandling.Ignore)]
        private NeoDictionaryKeyKind? keyKind;

        [JsonIgnore]
        public NeoDictionaryKeyKind KeyKind
        {
            get => keyKind ?? (resolvedShape is { } shape ? shape.DictionaryKeyKind : NeoDictionaryKeyKind.String);
            set => DeclaredKeyKind = value;
        }

        [JsonIgnore]
        internal NeoDictionaryKeyKind? DeclaredKeyKind
        {
            get => keyKind;
            set
            {
                keyKind = value;
                InvalidateResolvedShape();
            }
        }

        /// <summary>
        /// Present iff <see cref="keyKind"/> is Enum: the enum whose
        /// option ids are the only valid keys. The value wire shape is
        /// unchanged — entry keys are still strings that happen to be
        /// option ids of this enum.
        /// </summary>
        public string? keyEnumId;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? keyMemberId;
    }

    internal static class NeoDictionaryMemberContract
    {
        internal static string? GetValidationError(
            NeoDictionaryKeyKind? keyKind,
            string? keyEnumId,
            string? keyMemberId = null)
        {
            NeoDictionaryKeyKind effectiveKind =
                keyKind ?? NeoDictionaryKeyKind.String;
            if (!System.Enum.IsDefined(typeof(NeoDictionaryKeyKind), effectiveKind))
            {
                return $"has unknown keyKind ordinal '{(int)effectiveKind}'.";
            }
            if (effectiveKind == NeoDictionaryKeyKind.Value)
            {
                if (string.IsNullOrEmpty(keyMemberId))
                    return "uses keyKind 'Value' but is missing required field 'keyMemberId'.";
                if (keyEnumId is not null)
                    return "uses keyKind 'Value' but also defines field 'keyEnumId'.";
                return null;
            }
            if (keyMemberId is not null)
                return $"uses keyKind '{effectiveKind}' but also defines field 'keyMemberId'.";
            if (effectiveKind == NeoDictionaryKeyKind.Enum)
            {
                if (keyEnumId is null)
                {
                    return "uses keyKind 'Enum' but is missing required field 'keyEnumId'.";
                }
                if (keyEnumId.Length == 0)
                {
                    return "uses keyKind 'Enum' but field 'keyEnumId' is empty.";
                }
                return null;
            }
            if (keyEnumId is not null)
            {
                return "uses keyKind 'String' but also defines field 'keyEnumId'.";
            }
            return null;
        }
    }

    /// <summary>
    /// One derived index declared by a List member. The key is read from
    /// the Class entry field at <see cref="schemaKey"/>; <see cref="kind"/>
    /// selects zero-or-one versus zero-or-many lookup semantics.
    /// </summary>
    public sealed class ListIndexDefinition
    {
        public string schemaKey = null!;
        [JsonProperty("kind", NullValueHandling = NullValueHandling.Ignore)]
        private NeoListIndexKind? kind;

        [JsonIgnore]
        public NeoListIndexKind Kind
        {
            get => kind ?? NeoListIndexKind.Bucket;
            set => kind = value;
        }

        [JsonIgnore]
        internal NeoListIndexKind? DeclaredKind => kind;
    }

    /// <summary>Authoring layout for one Class field shown in a List.</summary>
    public sealed class ListColumnSetting
    {
        public string memberKey = null!;
        public double? width;
        [JsonProperty("visibility", NullValueHandling = NullValueHandling.Ignore)]
        private NeoColumnVisibilityKind? visibility;
        [JsonProperty("pin", NullValueHandling = NullValueHandling.Ignore)]
        private NeoColumnPinKind? pin;
        [JsonProperty("overflow", NullValueHandling = NullValueHandling.Ignore)]
        private NeoColumnOverflowKind? overflow;

        [JsonIgnore]
        public NeoColumnVisibilityKind Visibility
        {
            get => visibility ?? NeoColumnVisibilityKind.Visible;
            set => visibility = value;
        }

        [JsonIgnore]
        public NeoColumnPinKind Pin
        {
            get => pin ?? NeoColumnPinKind.None;
            set => pin = value;
        }

        [JsonIgnore]
        public NeoColumnOverflowKind Overflow
        {
            get => overflow ?? NeoColumnOverflowKind.Clip;
            set => overflow = value;
        }
    }

    /// <summary>Mirror of TS-side <c>TMemberList</c>.</summary>
    public class ListMember : Member<string[]?>
    {
        public string entryMemberId = null!;

        /// <summary>
        /// Ordered (or absent) stores entries inline as a
        /// <c>string[]</c> of entry value ids, array order is the list
        /// order. Unordered uses the stored value only as the
        /// null-vs-present discriminator — <c>null</c> or <c>[]</c>;
        /// membership resolves by join over
        /// <see cref="MemberValue.containerId"/>). Immutable after
        /// creation.
        /// </summary>
        [JsonProperty("listKind", NullValueHandling = NullValueHandling.Ignore)]
        private NeoListKind? listKind;

        [JsonIgnore]
        public NeoListKind ListKind
        {
            get => listKind ?? (resolvedShape is { } shape ? shape.ListKind : NeoListKind.Ordered);
            set => DeclaredListKind = value;
        }

        [JsonIgnore]
        internal NeoListKind? DeclaredListKind
        {
            get => listKind;
            set
            {
                listKind = value;
                InvalidateResolvedShape();
            }
        }

        /// <summary>
        /// Optional derived indexes over String or single-select Enum fields
        /// on Class entries. The maps themselves are runtime-only and are
        /// never serialized.
        /// </summary>
        public ListIndexDefinition[]? indexes;

        /// <summary>Optional authoring layout retained for export round trips.</summary>
        public ListColumnSetting[]? columnSettings;
    }

    /// <summary>
    /// Mirror of TS-side <c>TMemberSet</c> (P108): an ordered List whose
    /// entries are unique by <see cref="NeoSetEntryKey"/>. Every List read
    /// applies; positional writes do not.
    /// </summary>
    public sealed class SetMember : ListMember
    {
    }

    /// <summary>
    /// Mirror of TS-side <c>TMemberClass</c>: a class member or, with an
    /// interface in place of a class, an interface member (P113 §4.1). Read
    /// the declared type through <see cref="TryGetDeclaredClassId"/> or
    /// <see cref="TryGetInterfaceId"/>; a row's class through
    /// <see cref="NeoMemberClass.RowClassId"/>.
    /// </summary>
    public sealed class ClassMember : Member<Dictionary<string, string>?>
    {
        [JsonProperty("classId")]
        private string? classId;

        [JsonProperty("interfaceId")]
        private string? interfaceId;

        // The two wire fields are restored independently, before resolving the union.
        internal ref string? ChainClassId => ref classId;
        internal ref string? ChainInterfaceId => ref interfaceId;

        /// <summary>The declared class, unless this is an interface member.</summary>
        public bool TryGetDeclaredClassId(out string declaredClassId)
        {
            declaredClassId = classId!;
            return classId is not null;
        }

        /// <summary>The declared interface, if this is an interface member.</summary>
        public bool TryGetInterfaceId(out string declaredInterfaceId)
        {
            declaredInterfaceId = interfaceId!;
            return interfaceId is not null;
        }

        /// <summary>The declared class; null on an interface member.</summary>
        internal string? DeclaredClassId
        {
            get => classId;
            set
            {
                classId = value;
                if (value is null)
                    return;
                interfaceId = null;
                interfaceArguments = null;
            }
        }

        /// <summary>The declared interface; null on a class member.</summary>
        internal string? DeclaredInterfaceId
        {
            get => interfaceId;
            set
            {
                interfaceId = value;
                if (value is null)
                    return;
                classId = null;
                classArguments = null;
            }
        }

        /// <summary>The declared class or interface, for messages.</summary>
        internal string DeclaredTypeId => classId ?? interfaceId!;

        /// <summary>The kind of type info the declared type projects.</summary>
        internal MemberKind TypeKind => interfaceId is null ? MemberKind.Class : MemberKind.Interface;

        /// <summary>The declared class's or interface's arguments.</summary>
        internal Dictionary<string, TypeBinding>? TypeArguments => classArguments ?? interfaceArguments;

        /// <summary>The declared type as type info.</summary>
        internal TypeInfo DeclaredTypeInfo(bool required, Dictionary<string, TypeInfo>? typeArguments)
        {
            if (interfaceId is not null)
            {
                return new InterfaceTypeInfo
                {
                    type = MemberKind.Interface,
                    required = required,
                    interfaceId = interfaceId,
                    typeArguments = typeArguments,
                };
            }
            return new ClassTypeInfo
            {
                type = MemberKind.Class,
                required = required,
                classId = classId!,
                typeArguments = typeArguments,
            };
        }

        /// <summary>
        /// The class of a row in this slot: the row's own class, else the
        /// declared class. An interface slot's rows always name their class
        /// (P113 §4.2).
        /// </summary>
        internal string RowClassId(string? rowClassId)
        {
            if (!string.IsNullOrEmpty(rowClassId))
                return rowClassId!;
            if (classId is not null)
                return classId;
            throw new InvalidOperationException(
                $"A value in {name} must name its class, because {name} is typed {interfaceId}.");
        }

        /// <summary>
        /// Present iff <see cref="interfaceId"/> names a generic interface:
        /// its arguments, keyed by the interface's param ids (P113 §4.4).
        /// Immutable after creation.
        /// </summary>
        [JsonConverter(typeof(TypeArgumentsConverter))]
        public Dictionary<string, TypeBinding>? interfaceArguments;

        /// <summary>
        /// Selects a full Class value or recursive sparse override graph.
        /// </summary>
        [JsonProperty("payload", NullValueHandling = NullValueHandling.Ignore)]
        private NeoMemberPayloadKind? payload;

        [JsonIgnore]
        public NeoMemberPayloadKind Payload
        {
            get => payload ?? (resolvedShape is { } shape ? shape.Payload : NeoMemberPayloadKind.Full);
            set => DeclaredPayload = value;
        }

        [JsonIgnore]
        internal NeoMemberPayloadKind? DeclaredPayload
        {
            get => payload;
            set
            {
                payload = value;
                InvalidateResolvedShape();
            }
        }

        /// <summary>
        /// Present iff the declared class has
        /// unbound generics in scope: the constructed class's arguments,
        /// keyed by target param id (specs/class-generics.md
        /// Decision 7). Complete-or-absent; immutable after creation.
        /// Absent (<c>null</c>) means a plain (non-constructed) reference —
        /// the same semantics as the web model. Each argument is a P127 §12.1
        /// type argument: a closed type or a forwarded parameter.
        /// </summary>
        [JsonConverter(typeof(TypeArgumentsConverter))]
        public Dictionary<string, TypeBinding>? classArguments;

        /// <summary>
        /// Synthetic placement of a class value known only by its row
        /// (<see cref="NeoGeneratedTypesSupport.UnplacedClassMember"/>).
        /// </summary>
        [JsonIgnore]
        internal bool unplaced;

        /// <summary>Optional authored schema-key ordering metadata.</summary>
        public string[]? schemaKeyOrder;
    }

    /// <summary>
    /// Mirror of TS-side <c>IMemberGenericBase</c>
    /// (specs/class-generics.md Decision 5). A Generic member is a
    /// placeholder slot: it never holds a value un-substituted (every value
    /// exists under a closed context where
    /// <c>NeoGenericResolution.SubstituteMember</c> has already replaced
    /// it with the terminal binding member), so <c>TValue</c> is
    /// <c>object?</c>. Defaults belong to this declaration; nullability comes
    /// from the binding type.
    /// </summary>
    public sealed class TupleMember : Member<string[]?>
    {
        public string[] elementMemberIds = null!;
    }

    /// <summary>
    /// P127 §1.3. An <c>object</c>, <c>ValueType</c>, <c>Enum</c>,
    /// <c>Type</c>, <c>CultureInfo</c> or <c>NumberFormatInfo</c> slot,
    /// narrowed by <see cref="objectType"/> (absent means <c>object</c>). A
    /// held non-row value stores its payload with the row's
    /// <see cref="MemberValueBase.valueType"/>.
    /// </summary>
    public sealed class ObjectMember : Member<object?>
    {
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public NeoObjectTypeKind? objectType;
    }

    public sealed class GenericMember : Member<object?>
    {
        /// <summary>Id of a generic param in this member's placement scope.</summary>
        public string genericParamId = null!;

        /// <summary>
        /// Selects a full value or recursive sparse Partial value.
        /// Animation system definitions use this for Partial&lt;TTarget&gt;.
        /// </summary>
        [JsonProperty("payload", NullValueHandling = NullValueHandling.Ignore)]
        private NeoMemberPayloadKind? payload;

        [JsonIgnore]
        public NeoMemberPayloadKind Payload
        {
            get => payload ?? (resolvedShape is { } shape ? shape.Payload : NeoMemberPayloadKind.Full);
            set => DeclaredPayload = value;
        }

        [JsonIgnore]
        internal NeoMemberPayloadKind? DeclaredPayload
        {
            get => payload;
            set
            {
                payload = value;
                InvalidateResolvedShape();
            }
        }
    }

    /// <summary>Mirror of TS-side <c>TMemberEnum</c>.</summary>
    public sealed class EnumMember : Member<string[]?>
    {
        public string enumId = null!;
        [JsonProperty("selection", NullValueHandling = NullValueHandling.Ignore)]
        private NeoMemberSelectionKind? selection;

        [JsonIgnore]
        public NeoMemberSelectionKind Selection
        {
            get => selection ?? (resolvedShape is { } shape ? shape.Selection : NeoMemberSelectionKind.Single);
            set => DeclaredSelection = value;
        }

        [JsonIgnore]
        internal NeoMemberSelectionKind? DeclaredSelection
        {
            get => selection;
            set
            {
                selection = value;
                InvalidateResolvedShape();
            }
        }
    }

    /// <summary>
    /// Mirror of TS-side <c>TMemberLookup</c>.
    /// <see cref="collectionValueId"/> is <c>string | null | undefined</c>
    /// on sparse overrides. Absence inherits the ancestor declaration while a
    /// present <c>null</c> explicitly clears it. On a full declaration, null
    /// and absence both mean that the runtime resolves the collection value
    /// from its placement.
    /// </summary>
    public sealed class LookupMember : Member<string[]?>, ISchemaResolutionSite
    {
        /// <summary>The collection the lookup selects from; null for an unbound reference (P107), whose rows resolve by id.</summary>
        public string? collectionMemberId;
        private string? _collectionValueId;
        private bool collectionValueIdWasAssigned;

        [JsonIgnore]
        internal bool CollectionValueIdWasAssigned => collectionValueIdWasAssigned;

        /// <summary>The runtime's resolution of this lookup's collection, for one client's schema.</summary>
        [JsonIgnore]
        internal LookupCollectionTarget? collectionTarget;

        void ISchemaResolutionSite.ForgetResolution() => collectionTarget = null;

        public string? collectionValueId
        {
            get => _collectionValueId;
            set
            {
                _collectionValueId = value;
                collectionValueIdWasAssigned = true;
                OwnResolutionMetadata();
                resolvedShape?.SetChainResolvedValue("collectionValueId", value);
            }
        }

        [JsonIgnore]
        public string? CollectionValueId =>
            resolvedShape is null
                ? _collectionValueId
                : resolvedShape.GetChainResolvedValue<string>("collectionValueId");

        /// <summary>Optional declared Lookup type metadata.</summary>
        public TypeInfo? declaredTypeInfo;

        [JsonProperty("selection", NullValueHandling = NullValueHandling.Ignore)]
        private NeoMemberSelectionKind? selection;

        [JsonIgnore]
        public NeoMemberSelectionKind Selection
        {
            get => selection ?? (resolvedShape is { } shape ? shape.Selection : NeoMemberSelectionKind.Single);
            set => DeclaredSelection = value;
        }

        [JsonIgnore]
        internal NeoMemberSelectionKind? DeclaredSelection
        {
            get => selection;
            set
            {
                selection = value;
                InvalidateResolvedShape();
            }
        }
    }

    /// <summary>
    /// Mirror of TS-side <c>TMemberDialogueLookup</c>. The stored value is a
    /// <c>string[]</c> of <c>dialogueId</c>s (like Lookup), but the candidates
    /// are the project's manually-triggerable dialogues rather than a
    /// collection's entries. <see cref="dialogueGroupId"/> optionally scopes the
    /// selectable dialogues to a single (Standard) dialogue group; <c>null</c>
    /// means any manually-triggerable dialogue.
    /// </summary>
    public sealed class DialogueLookupMember : Member<string[]?>
    {
        [JsonProperty("selection", NullValueHandling = NullValueHandling.Ignore)]
        private NeoMemberSelectionKind? selection;

        [JsonIgnore]
        public NeoMemberSelectionKind Selection
        {
            get => selection ?? (resolvedShape is { } shape ? shape.Selection : NeoMemberSelectionKind.Single);
            set => DeclaredSelection = value;
        }

        [JsonIgnore]
        internal NeoMemberSelectionKind? DeclaredSelection
        {
            get => selection;
            set
            {
                selection = value;
                InvalidateResolvedShape();
            }
        }
        public string? dialogueGroupId;
    }

    public sealed class ExtensionMemberDescriptor
    {
        public TypeInfo receiverType = null!;
        public int genericParameterCount;
    }

    /// <summary>
    /// Mirror of TS-side <c>TMemberNSProperty</c>. The stored value is
    /// always null (the runtime computes it via <c>getter</c>), so
    /// <c>TValue</c> is <c>object?</c>. <see cref="code"/> is
    /// client-authored NeoScript; <see cref="returnTypeInfo"/> is the
    /// declared return type; <see cref="getter"/> and <see cref="setter"/>
    /// are the server-compiled IR bodies. A set-only row (P127 §5) has no
    /// <see cref="code"/> or <see cref="getter"/>, and a contract row has no
    /// bodies at all.
    /// </summary>
    public sealed class NSPropertyMember : Member<object?>
    {
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public NeoEffectKind? memo;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public float? effectSeconds;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public float? effectMilliseconds;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public int? effectFrames;

        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public ExtensionMemberDescriptor? extension;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public FunctionGenericParam[]? genericParams;
        public string code = null!;
        public TypeInfo returnTypeInfo = null!;
        public FunctionWithReturnType getter = null!;
        public string? setterCode;
        public FunctionWithReturnType? setter;
        /// <summary>The site a write the runtime makes to this property resolves through.</summary>
        [JsonIgnore]
        internal CallGetterPointer? setterSite;

        /// <summary>
        /// P127 §5. Absent reads as GetSet with a setter body, otherwise Get.
        /// An <c>init</c> body (<c>GetInit</c>, <c>Init</c>) is stored in
        /// <see cref="setterCode"/>.
        /// </summary>
        [JsonIgnore]
        public NeoPropertyAccessorsKind Accessors
        {
            get => DeclaredAccessors ?? (setterCode is null ? NeoPropertyAccessorsKind.Get : NeoPropertyAccessorsKind.GetSet);
            set => DeclaredAccessors = value;
        }
    }

    /// <summary>
    /// Mirror of TS-side <c>INSParameterDefault</c> (P65 §3.1). Present iff
    /// the parameter is defaulted; a present wrapper with a null
    /// <see cref="value"/> is an explicit null default. The payload carries no
    /// kind of its own — it is interpreted by the parameter's own
    /// <c>type</c>/<c>enumId</c>: bool, integer, float (a number or a stored
    /// float string, P127 §12.1), decimal canonical string, string, a single
    /// enum option id, or a flags enum's number (P127 §4.1). P127 §4.1's
    /// <c>{ default: true }</c> form (<see cref="isDefault"/>) carries no
    /// value: it is the parameter type's default under the call's bindings.
    /// </summary>
    public sealed class ParameterDefaultValue
    {
        public object? value;
        [JsonProperty("default", NullValueHandling = NullValueHandling.Ignore)]
        public bool? isDefault;

        public bool ShouldSerializevalue() => isDefault != true;
    }

    /// <summary>
    /// P127 §4.3. A parameter's nullable flow attributes. Non-empty when
    /// present; <see cref="disallowNull"/> is stored only as <c>true</c>.
    /// </summary>
    public sealed class ParameterFlow
    {
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public bool? maybeNullWhen;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public bool? notNullWhen;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public bool? disallowNull;
    }

    /// <summary>
    /// #2395. Reads an override's <c>argumentDefaults</c>: an array of
    /// default wrappers, each null or one <see cref="FunctionArgumentTypeInfo.defaultValue"/>.
    /// </summary>
    public sealed class ArgumentDefaultsConverter : JsonConverter
    {
        public override bool CanConvert(Type objectType) =>
            objectType == typeof(ParameterDefaultValue?[]);

        public override object? ReadJson(
            JsonReader reader,
            Type objectType,
            object? existingValue,
            JsonSerializer serializer)
        {
            JToken token = JToken.Load(reader);
            if (token.Type == JTokenType.Null)
                return null;
            if (token is not JArray entries)
            {
                throw new JsonSerializationException(
                    "Function member 'argumentDefaults' must be an array when present.");
            }
            var defaults = new ParameterDefaultValue?[entries.Count];
            for (int index = 0; index < entries.Count; index++)
            {
                JToken entry = entries[index];
                defaults[index] = entry.Type == JTokenType.Null
                    ? null
                    : FunctionArgumentTypeInfoConverter.ReadParameterDefault(entry);
            }
            return defaults;
        }

        public override void WriteJson(
            JsonWriter writer,
            object? value,
            JsonSerializer serializer)
        {
            throw new NotSupportedException();
        }
    }

    [JsonConverter(typeof(FunctionArgumentTypeInfoConverter))]
    public sealed class FunctionArgumentTypeInfo : TypeInfo
    {
        public string name = null!;
        /// <summary>
        /// P65 §3.1 — the parameter's constant default. Absent means no
        /// default; <c>{ value: null }</c> is an explicit null default.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public ParameterDefaultValue? defaultValue;
        /// <summary>P127 §4.3. Absent means by value. An Out parameter takes no default.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public NeoParameterModeKind? mode;
        /// <summary>P127 §4.3. Nullable flow attributes; absent when none.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public ParameterFlow? flow;
        /// <summary>P127 §1.3. The narrowing of an Object-kind parameter.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public NeoObjectTypeKind? objectType;
        public string? classId;
        public string? interfaceId;
        public string? enumId;
        public TypeInfo? entryTypeInfo;
        public TupleElementTypeInfo[]? elements;
        public string? collectionMemberId;
        public string? collectionValueId;
        public string? keyEnumId;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public TypeInfo? keyTypeInfo;
        public string? listMemberId;
        public string? ownerClassId;
        /// <summary>P113 §2.4. The declaring interface of a Generic argument's param.</summary>
        public string? ownerInterfaceId;
        public string? genericParamId;
        /// <summary>P110 §4. Set with <see cref="index"/> on a function's own type parameter.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? ownerMemberId;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public int? index;
        public Dictionary<string, TypeInfo>? typeArguments;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        [JsonConverter(typeof(FunctionReturnTypeInfoConverter))]
        public TypeInfo? returnTypeInfo;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public TypeInfo[]? argumentTypes;
        /// <summary>P112 §5.2. A <c>Reference&lt;T&gt;</c> parameter's target.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public TypeInfo? targetTypeInfo;
    }

    public class FunctionArgumentTypeInfoConverter : JsonConverter
    {
        public override bool CanWrite => false;

        public override bool CanConvert(Type objectType)
        {
            return objectType == typeof(FunctionArgumentTypeInfo);
        }

        public override object ReadJson(
            JsonReader reader,
            Type objectType,
            object? existingValue,
            JsonSerializer serializer)
        {
            var json = NeoJsonObjectReader.Read(reader);
            var typeToken = json["type"] ?? throw new JsonSerializationException(
                "Function argument type info is missing 'type'.");
            var type = ReadArgumentType(typeToken);
            if (type == MemberKind.Function
                || type == MemberKind.NSFunction
                || type == MemberKind.FunctionRef
                || type == MemberKind.Unknown
                || type == MemberKind.Void)
            {
                throw new JsonSerializationException(
                    $"Type '{typeToken}' is not valid for a Function argument.");
            }

            TupleElementTypeInfo[]? elements = json["elements"]?.ToObject<TupleElementTypeInfo[]>(serializer);
            if (type == MemberKind.Tuple)
                TupleTypeInfo.ValidateElements(elements);
            string name = json.Value<string>("name") ?? throw new JsonSerializationException(
                "Function argument type info is missing 'name'.");
            NeoParameterModeKind? mode = json["mode"] is null
                ? null
                : StrictRecordShapeEnums.ReadRequired<NeoParameterModeKind>(json, "mode", $"Parameter '{name}'");
            ParameterDefaultValue? defaultValue = ReadParameterDefault(json["defaultValue"]);
            if (mode == NeoParameterModeKind.Out && defaultValue is not null)
            {
                throw new JsonSerializationException(
                    $"Out parameter '{name}' cannot declare a default value.");
            }
            StrictRecordShapeEnums.ValidateOptional<NeoObjectTypeKind>(json, "objectType", $"Parameter '{name}'");
            return new FunctionArgumentTypeInfo
            {
                name = name,
                type = type,
                required = json.Value<bool?>("required") ?? false,
                defaultValue = defaultValue,
                mode = mode,
                flow = ReadParameterFlow(json["flow"], name),
                objectType = json["objectType"] is null ? null : (NeoObjectTypeKind?)json.Value<int>("objectType"),
                classId = json.Value<string>("classId"),
                interfaceId = json.Value<string>("interfaceId"),
                enumId = json.Value<string>("enumId"),
                entryTypeInfo = json["entryTypeInfo"]?.ToObject<TypeInfo>(serializer),
                elements = elements,
                collectionMemberId = json.Value<string>("collectionMemberId"),
                collectionValueId = json.Value<string>("collectionValueId"),
                keyEnumId = json.Value<string>("keyEnumId"),
                keyTypeInfo = json["keyTypeInfo"]?.ToObject<TypeInfo>(serializer),
                listMemberId = json.Value<string>("listMemberId"),
                ownerClassId = json.Value<string>("ownerClassId"),
                ownerInterfaceId = json.Value<string>("ownerInterfaceId"),
                genericParamId = json.Value<string>("genericParamId"),
                ownerMemberId = json.Value<string>("ownerMemberId"),
                index = json.Value<int?>("index"),
                typeArguments = json["typeArguments"]?.ToObject<Dictionary<string, TypeInfo>>(serializer),
                returnTypeInfo = ReadDelegateReturnType(
                    json["returnTypeInfo"],
                    serializer),
                argumentTypes = json["argumentTypes"]?.ToObject<TypeInfo[]>(serializer),
                targetTypeInfo = json["targetTypeInfo"]?.ToObject<TypeInfo>(serializer),
            };
        }

        public override void WriteJson(
            JsonWriter writer,
            object? value,
            JsonSerializer serializer)
        {
            throw new NotSupportedException();
        }

        private static MemberKind ReadArgumentType(JToken typeToken)
        {
            if (typeToken.Type == JTokenType.String)
            {
                return typeToken.Value<string>() switch
                {
                    "Unknown" => MemberKind.Unknown,
                    "Void" => MemberKind.Void,
                    string value => throw new JsonSerializationException(
                        $"Unknown Function argument type '{value}'."),
                    _ => throw new JsonSerializationException(
                        "Function argument type is invalid."),
                };
            }
            return (MemberKind)typeToken.Value<int>();
        }

        /// <summary>
        /// P65 §3.1 — reads the <c>{ value }</c> default wrapper, or P127
        /// §4.1's <c>{ default: true }</c>. Only the §1.2 constant scalars are
        /// legal payloads, so anything structured is a malformed export rather
        /// than a tolerable unknown.
        /// </summary>
        internal static ParameterDefaultValue? ReadParameterDefault(JToken? token)
        {
            if (token is null)
                return null;
            if (token is not JObject wrapper)
            {
                throw new JsonSerializationException(
                    "Function argument 'defaultValue' must be an object when present.");
            }
            if (wrapper.Property("default") is JProperty defaultLiteral)
            {
                if (defaultLiteral.Value.Type != JTokenType.Boolean
                    || !defaultLiteral.Value.Value<bool>()
                    || wrapper.Count != 1)
                {
                    throw new JsonSerializationException(
                        "Function argument 'defaultValue' must be exactly { default: true } when it declares 'default'.");
                }
                return new ParameterDefaultValue { isDefault = true };
            }
            if (!wrapper.TryGetValue("value", out JToken? valueToken))
            {
                throw new JsonSerializationException(
                    "Function argument 'defaultValue' is missing 'value'.");
            }
            object? value = valueToken.Type switch
            {
                JTokenType.Null => null,
                JTokenType.Boolean => valueToken.Value<bool>(),
                JTokenType.Integer => valueToken.Value<long>(),
                JTokenType.Float => valueToken.Value<double>(),
                JTokenType.String => valueToken.Value<string>(),
                _ => throw new JsonSerializationException(
                    $"Function argument 'defaultValue' payload of type {valueToken.Type} is not a P65 §1.2 constant."),
            };
            return new ParameterDefaultValue { value = value };
        }

        /// <summary>P127 §4.3. A non-empty <c>flow</c> object of known boolean keys.</summary>
        private static ParameterFlow? ReadParameterFlow(JToken? token, string name)
        {
            if (token is null)
                return null;
            if (token is not JObject { Count: > 0 } obj)
            {
                throw new JsonSerializationException(
                    $"Parameter '{name}' field 'flow' must be a non-empty object when present.");
            }
            var flow = new ParameterFlow();
            foreach (JProperty property in obj.Properties())
            {
                if (property.Value.Type != JTokenType.Boolean)
                {
                    throw new JsonSerializationException(
                        $"Parameter '{name}' flow field '{property.Name}' must be a boolean.");
                }
                bool value = property.Value.Value<bool>();
                switch (property.Name)
                {
                    case "maybeNullWhen":
                        flow.maybeNullWhen = value;
                        break;
                    case "notNullWhen":
                        flow.notNullWhen = value;
                        break;
                    case "disallowNull" when value:
                        flow.disallowNull = true;
                        break;
                    case "disallowNull":
                        throw new JsonSerializationException(
                            $"Parameter '{name}' flow field 'disallowNull' must be true when present.");
                    default:
                        throw new JsonSerializationException(
                            $"Parameter '{name}' flow has unknown field '{property.Name}'.");
                }
            }
            return flow;
        }

        private static TypeInfo? ReadDelegateReturnType(
            JToken? token,
            JsonSerializer serializer)
        {
            if (token is null || token.Type == JTokenType.Null)
                return null;
            if (token is not JObject obj)
            {
                throw new JsonSerializationException(
                    "Delegate returnTypeInfo must be an object when present.");
            }
            if (obj["type"]?.Type == JTokenType.String
                && obj["type"]!.Value<string>() == "Void")
            {
                return new VoidTypeInfo
                {
                    type = MemberKind.Void,
                    required = obj.Value<bool?>("required") ?? true,
                };
            }
            return obj.ToObject<TypeInfo>(serializer);
        }
    }

    /// <summary>A type parameter a function declares (P110 §4).</summary>
    [JsonConverter(typeof(FunctionGenericParamConverter))]
    public sealed class FunctionGenericParam
    {
        public string name = null!;
        /// <summary>
        /// P127 §4.7. Class, Interface and Enum type infos, and the
        /// <c>Enum</c> object type info, in source order; non-empty when
        /// present. Class and Interface entries may be nullable
        /// (<c>required: false</c>).
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public TypeInfo[]? constraints;
        /// <summary>The type a call that names none binds, or null for none.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public TypeInfo? defaultType;

        /// <summary>The class constraint is stored before any interface constraints.</summary>
        [JsonIgnore]
        public ClassTypeInfo? ClassConstraint =>
            constraints is { Length: > 0 } ? constraints[0] as ClassTypeInfo : null;
    }

    /// <summary>
    /// Strict reader for <see cref="FunctionGenericParam"/>: the P127 §4.7
    /// <c>constraints</c> list replaces the single <c>constraint</c>.
    /// Read-only; default serialization handles writes.
    /// </summary>
    public sealed class FunctionGenericParamConverter : JsonConverter
    {
        public override bool CanWrite => false;

        public override bool CanConvert(Type objectType) => objectType == typeof(FunctionGenericParam);

        public override object? ReadJson(
            JsonReader reader,
            Type objectType,
            object? existingValue,
            JsonSerializer serializer)
        {
            if (reader.TokenType == JsonToken.Null)
                return null;
            var obj = NeoJsonObjectReader.Read(reader);
            string name = obj.Value<string>("name") ?? throw new JsonSerializationException(
                "Function generic param is missing 'name'.");
            if (obj.Property("constraint") is not null)
            {
                throw new JsonSerializationException(
                    $"Function generic param '{name}' uses removed field 'constraint'; schema "
                    + $"{NeoProjectExportContract.CurrentSchemaVersion} requires 'constraints'.");
            }
            var parameter = new FunctionGenericParam
            {
                name = name,
                defaultType = obj["defaultType"]?.ToObject<TypeInfo>(serializer),
            };
            if (obj.Property("constraints") is not JProperty constraints)
                return parameter;
            if (constraints.Value is not JArray { Count: > 0 } list)
            {
                throw new JsonSerializationException(
                    $"Function generic param '{name}' field 'constraints' must be a non-empty array when present.");
            }
            parameter.constraints = new TypeInfo[list.Count];
            for (int index = 0; index < list.Count; index++)
            {
                TypeInfo constraint = list[index].ToObject<TypeInfo>(serializer)
                    ?? throw new JsonSerializationException(
                        $"Function generic param '{name}' has a null constraint.");
                bool nullable = constraint is ClassTypeInfo or InterfaceTypeInfo or ObjectTypeInfo { objectType: NeoObjectTypeKind.Enum };
                bool admitted = nullable
                    || constraint is EnumTypeInfo
                    || constraint is ObjectTypeInfo { objectType: NeoObjectTypeKind.Enum };
                if (!admitted || (!constraint.required && !nullable))
                {
                    throw new JsonSerializationException(
                        $"Function generic param '{name}' constraint {index} must be a Class, Interface or Enum type, and only a Class, Interface or general Enum constraint may be nullable.");
                }
                parameter.constraints[index] = constraint;
            }
            return parameter;
        }

        public override void WriteJson(
            JsonWriter writer,
            object? value,
            JsonSerializer serializer)
        {
            throw new NotSupportedException();
        }
    }

    /// <summary>Mirror of TS-side <c>TMemberFunction</c>.</summary>
    public sealed class FunctionMember : Member<object?>
    {
        [JsonConverter(typeof(FunctionReturnTypeInfoConverter))]
        public TypeInfo returnTypeInfo = null!;
        public FunctionArgumentTypeInfo[] argumentTypes = null!;
        /// <summary>
        /// #2395. An override's own parameter defaults, aligned with its
        /// declaration's parameters, null where it declares none. Absent
        /// inherits the nearest declared defaults.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        [JsonConverter(typeof(ArgumentDefaultsConverter))]
        public ParameterDefaultValue?[]? argumentDefaults;
        /// <summary>
        /// #2410. An override's own parameter names, aligned with its
        /// declaration's parameters. Absent inherits the nearest declared names.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string[]? argumentNames;
        /// <summary>P110 §4. The function's own type parameters; null when it has none.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public FunctionGenericParam[]? genericParams;
        [JsonProperty("dispatch", NullValueHandling = NullValueHandling.Ignore)]
        private NeoFunctionDispatchKind? dispatch;

        /// <summary>P127 §6. Present only as <c>true</c>, on a user-defined operator.</summary>
        [JsonProperty("operator", NullValueHandling = NullValueHandling.Ignore)]
        private bool? isOperator;

        [JsonIgnore]
        public bool IsOperator
        {
            get => isOperator == true;
            set => isOperator = value ? true : null;
        }


        [JsonIgnore]
        public NeoFunctionDispatchKind Dispatch
        {
            get => dispatch ?? (resolvedShape is { } shape ? shape.Dispatch : NeoFunctionDispatchKind.Synchronous);
            set => DeclaredDispatch = value;
        }

        [JsonIgnore]
        internal NeoFunctionDispatchKind? DeclaredDispatch
        {
            get => dispatch;
            set
            {
                dispatch = value;
                InvalidateResolvedShape();
            }
        }

        /// <summary>
        /// P97 §1.4 — a native override never runs as an effect, but its
        /// explicit None still stops an inherited one for the chain below it.
        /// </summary>
        [JsonProperty("effect", NullValueHandling = NullValueHandling.Ignore)]
        private NeoEffectKind? effect;

        [JsonIgnore]
        public NeoEffectKind Effect
        {
            get => effect ?? (resolvedShape is { } shape ? shape.Effect : NeoEffectKind.None);
            set => DeclaredEffect = value;
        }

        [JsonIgnore]
        internal NeoEffectKind? DeclaredEffect
        {
            get => effect;
            set
            {
                effect = value;
                InvalidateResolvedShape();
            }
        }
    }

    /// <summary>
    /// NeoScript-backed callable schema member. Signature fields mirror
    /// <see cref="FunctionMember"/> while <see cref="code"/> and
    /// <see cref="action"/> carry the authored body and compiled IR.
    /// Override rows may omit any inherited field.
    /// </summary>
    public sealed class NSFunctionMember : Member<object?>
    {
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public ExtensionMemberDescriptor? extension;
        public string code = null!;
        /// <summary>The call site a direct invocation from C# dispatches through.</summary>
        [JsonIgnore]
        internal CallFunctionPointer? directCallSite;

        /// <summary>
        /// Optional authored body mode. Absent means custom NeoScript;
        /// UI means <see cref="uiAction"/> is the logic-builder IR.
        /// </summary>
        [JsonProperty("bodyMode", NullValueHandling = NullValueHandling.Ignore)]
        private NeoFunctionBodyKind? bodyMode;

        /// <summary>
        /// Single-instruction UI action retained for round trip. The compiled
        /// executable body remains <see cref="action"/>.
        /// </summary>
        public FunctionWithReturnType? uiAction;

        [JsonConverter(typeof(FunctionReturnTypeInfoConverter))]
        public TypeInfo returnTypeInfo = null!;

        public FunctionArgumentTypeInfo[] argumentTypes = null!;
        /// <summary>
        /// #2395. An override's own parameter defaults, aligned with its
        /// declaration's parameters, null where it declares none. Absent
        /// inherits the nearest declared defaults.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        [JsonConverter(typeof(ArgumentDefaultsConverter))]
        public ParameterDefaultValue?[]? argumentDefaults;
        /// <summary>
        /// #2410. An override's own parameter names, aligned with its
        /// declaration's parameters. Absent inherits the nearest declared names.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string[]? argumentNames;
        /// <summary>P110 §4. The function's own type parameters; null when it has none.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public FunctionGenericParam[]? genericParams;
        [JsonProperty("dispatch", NullValueHandling = NullValueHandling.Ignore)]
        private NeoFunctionDispatchKind? dispatch;

        /// <summary>P127 §6. Present only as <c>true</c>, on a user-defined operator.</summary>
        [JsonProperty("operator", NullValueHandling = NullValueHandling.Ignore)]
        private bool? isOperator;

        [JsonIgnore]
        public bool IsOperator
        {
            get => isOperator == true;
            set => isOperator = value ? true : null;
        }


        [JsonIgnore]
        public NeoFunctionDispatchKind Dispatch
        {
            get => dispatch ?? (resolvedShape is { } shape ? shape.Dispatch : NeoFunctionDispatchKind.Synchronous);
            set => DeclaredDispatch = value;
        }

        [JsonIgnore]
        public NeoFunctionBodyKind BodyMode
        {
            get => bodyMode ?? (resolvedShape is { } shape ? shape.BodyMode : NeoFunctionBodyKind.Code);
            set => DeclaredBodyMode = value;
        }

        /// <summary>
        /// P97 §1.4 — whether the runtime runs this function for every live
        /// instance of a class that resolves to it. Absent inherits along
        /// the override chain; an explicit None stops an inherited effect.
        /// </summary>
        [JsonProperty("effect", NullValueHandling = NullValueHandling.Ignore)]
        private NeoEffectKind? effect;

        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public float? effectSeconds;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public float? effectMilliseconds;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public int? effectFrames;

        [JsonIgnore]
        public NeoEffectKind Effect
        {
            get => effect ?? (resolvedShape is { } shape ? shape.Effect : NeoEffectKind.None);
            set => DeclaredEffect = value;
        }

        [JsonIgnore]
        internal NeoEffectKind? DeclaredEffect
        {
            get => effect;
            set
            {
                effect = value;
                InvalidateResolvedShape();
            }
        }

        [JsonIgnore]
        internal NeoFunctionDispatchKind? DeclaredDispatch
        {
            get => dispatch;
            set
            {
                dispatch = value;
                InvalidateResolvedShape();
            }
        }

        [JsonIgnore]
        internal NeoFunctionBodyKind? DeclaredBodyMode
        {
            get => bodyMode;
            set
            {
                bodyMode = value;
                InvalidateResolvedShape();
            }
        }
        public FunctionWithReturnType action = null!;
    }

    /// <summary>
    /// First-class callable value with a persisted positional signature.
    /// Values are either compiled closures or bound callable-member targets.
    /// </summary>
    public sealed class DelegateMember : Member<NeoDelegateValue?>
    {
        [JsonConverter(typeof(FunctionReturnTypeInfoConverter))]
        public TypeInfo returnTypeInfo = null!;
        public bool ShouldSerializereturnTypeInfo() => ShouldSerializeSignatureField(nameof(returnTypeInfo));
        public FunctionArgumentTypeInfo[] argumentTypes = null!;
        public bool ShouldSerializeargumentTypes() => ShouldSerializeSignatureField(nameof(argumentTypes));
    }

    /// <summary>
    /// Multicast void callable with a persisted positional signature (P62
    /// §2.1). There is no return slot — an action is always void — and the
    /// value is an insertion-ordered listener set of member targets. An
    /// omitted <see cref="Member{TValue}.defaultValue"/> means the empty
    /// set, never null.
    /// </summary>
    public sealed class ActionMember : Member<NeoActionValue?>
    {
        public FunctionArgumentTypeInfo[] argumentTypes = null!;
        public bool ShouldSerializeargumentTypes() => ShouldSerializeSignatureField(nameof(argumentTypes));
    }

    /// <summary>
    /// Reference to a callable member.
    /// </summary>
    public sealed class FunctionRefMember : Member<Dictionary<string, string>?>
    {
    }

    /// <summary>
    /// File reference payload shared by file-backed members.
    /// </summary>
    public class FileValue
    {
        public string fileId = null!;
    }

    /// <summary>
    /// Sprite reference payload. <see cref="sliceIndex"/> addresses the
    /// imported sprite slice for multi-sprite textures; single-sprite
    /// textures use index 0.
    /// </summary>
    public class SpriteValue : FileValue
    {
        [JsonProperty("sliceIndex", NullValueHandling = NullValueHandling.Ignore)]
        internal int? StoredSliceIndex
        {
            get; set;
        }

        /// <summary>The imported slice, or zero for an unsliced sprite.</summary>
        [JsonIgnore]
        public int sliceIndex
        {
            get => StoredSliceIndex ?? 0;
            set => StoredSliceIndex = value;
        }

        internal SpriteValue Copy() => (SpriteValue)MemberwiseClone();

        internal Dictionary<string, object?> RuntimeValue()
        {
            var value = new Dictionary<string, object?> { ["fileId"] = fileId };
            if (StoredSliceIndex is int slice)
                value["sliceIndex"] = slice;
            return value;
        }
    }

    /// <summary>
    /// P67 §6. The `{classId, variantId}` pair a `NeoVariant&lt;TTarget&gt;`
    /// member stores. A null <see cref="variantId"/> selects the base entry —
    /// the class itself with no variant applied — and is a real selection, not
    /// an absent one.
    /// </summary>
    public class VariantRefValue
    {
        public string classId = string.Empty;
        public string? variantId;
        /// <summary>
        /// P68 §6 — required for a lookup variant projected through a plain
        /// <c>NeoVariant&lt;T&gt;</c> member; null for plain and unbound handles.
        /// </summary>
        public string? rowValueId;
    }

    /// <summary>Mirror of TS-side <c>TMemberVariant</c>.</summary>
    public sealed class VariantMember : Member<VariantRefValue?>
    {
        public TypeInfo? targetTypeInfo;
        public TypeInfo? valueTypeInfo;
    }

    /// <summary>Mirror of TS-side <c>TMemberSprite</c>.</summary>
    public sealed class SpriteMember : Member<SpriteValue?>
    {
        public string? templateId;
    }

    /// <summary>Mirror of TS-side <c>TMemberAudio</c>.</summary>
    public sealed class AudioMember : Member<FileValue?>
    {
        public string? templateId;
    }

    /// <summary>Mirror of TS-side <c>TMemberVector2</c>.</summary>
    public sealed class Vector2Member : Member<NeoVector2Value?>
    {
    }

    /// <summary>Mirror of TS-side <c>TMemberVector2Int</c>.</summary>
    public sealed class Vector2IntMember : Member<NeoVector2Value?>
    {
    }

    /// <summary>Mirror of TS-side <c>TMemberVector3</c>.</summary>
    public sealed class Vector3Member : Member<NeoVector3Value?>
    {
    }

    /// <summary>Mirror of TS-side <c>TMemberVector3Int</c>.</summary>
    public sealed class Vector3IntMember : Member<NeoVector3Value?>
    {
    }

    /// <summary>Mirror of TS-side <c>TMemberColor</c>.</summary>
    public sealed class ColorMember : Member<NeoColorValue?>
    {
    }

    /// <summary>
    /// Mirror of TS-side <c>TMemberDecimal</c>
    /// (specs/decimal-member.md decision 5). The value is a canonical
    /// decimal string (see <see cref="NeoDecimalValues"/>) — on the wire and
    /// in storage a decimal value reuses the String row shape
    /// (<see cref="StringMemberValue"/>), so <c>TValue</c> is
    /// <c>string?</c>. Bounds are canonical decimal STRINGS (decision 3), not
    /// float64 — an exact bound like <c>"0.0000000000000000001"</c> means
    /// exactly that. Bounds are web-UI validation concerns only; the SDK
    /// never enforces them (parity with Float). <see cref="decimalPoints"/>
    /// is <c>number?</c> on the wire — nullable here.
    /// </summary>
    public sealed class DecimalMember : Member<string?>
    {
        public string? minValue;
        public string? maxValue;
        public double? decimalPoints;
    }

    public class MemberConverter : DiscriminatedConverter<Member>
    {
        protected override string DiscriminatorField => "kind";

        protected override void ValidateObjectBeforeDiscriminator(JObject obj)
        {
            RecordShapeContractGuard.ValidateMemberRecord(obj);
        }

        protected override void ValidateObject(JObject obj, Type concrete)
        {
            // P42 decision D10 — a declaration default is never an animation
            // override graph, so a `~partial` envelope in one is invalid.
            // MemberValueBaseConverter raises the same error, but only this
            // site can name the member and its kind.
            PartialLeafPositionGuard.RejectMemberDeclarationDefault(obj, concrete);
            if (concrete == typeof(DictionaryMember))
            {
                ValidateDictionaryKeyContract(obj);
            }
        }

        private static void ValidateDictionaryKeyContract(JObject obj)
        {
            JToken? keyKindToken = obj["keyKind"];
            if (keyKindToken is not null
                && keyKindToken.Type != JTokenType.Null
                && keyKindToken.Type != JTokenType.Integer)
            {
                throw new JsonSerializationException(
                    "Dictionary member field 'keyKind' must be a numeric enum ordinal.");
            }
            JToken? keyEnumIdToken = obj["keyEnumId"];
            if (keyEnumIdToken is not null
                && keyEnumIdToken.Type != JTokenType.Null
                && keyEnumIdToken.Type != JTokenType.String)
            {
                throw new JsonSerializationException(
                    "Dictionary member field 'keyEnumId' must be a string or null.");
            }

            JToken? keyMemberIdToken = obj["keyMemberId"];
            if (keyMemberIdToken is not null && keyMemberIdToken.Type is not (JTokenType.Null or JTokenType.String))
                throw new JsonSerializationException("Dictionary member field 'keyMemberId' must be a string or null.");
            string? error = NeoDictionaryMemberContract.GetValidationError(
                keyKindToken?.Type == JTokenType.Integer
                    ? (NeoDictionaryKeyKind?)keyKindToken.Value<int>()
                    : null,
                keyEnumIdToken?.Value<string>(),
                keyMemberIdToken?.Value<string>());
            if (error is not null)
            {
                throw new JsonSerializationException($"Dictionary member {error}");
            }
        }

        protected override void OnPopulated(JObject obj, Member instance)
        {
            instance.RecordDeclaredWireFields(obj.Properties());
        }

        protected override Type? ResolveSubclass(JToken discriminator)
        {
            // The TS-side `MemberKind` is a numeric enum on the
            // wire. Newtonsoft surfaces the JSON number as a long; cast
            // through int to land on the enum.
            var value = (MemberKind)discriminator.Value<int>();
            switch (value)
            {
                case MemberKind.Null:
                    return typeof(NullMember);
                case MemberKind.Bool:
                    return typeof(BoolMember);
                case MemberKind.Int:
                    return typeof(IntMember);
                case MemberKind.Float:
                    return typeof(FloatMember);
                case MemberKind.String:
                    return typeof(StringMember);
                case MemberKind.Dictionary:
                    return typeof(DictionaryMember);
                case MemberKind.List:
                    return typeof(ListMember);
                case MemberKind.Set:
                    return typeof(SetMember);
                case MemberKind.Tuple:
                    return typeof(TupleMember);
                case MemberKind.Object:
                    return typeof(ObjectMember);
                case MemberKind.Class:
                    return typeof(ClassMember);
                case MemberKind.Enum:
                    return typeof(EnumMember);
                case MemberKind.Lookup:
                    return typeof(LookupMember);
                case MemberKind.DialogueLookup:
                    return typeof(DialogueLookupMember);
                case MemberKind.NSProperty:
                    return typeof(NSPropertyMember);
                case MemberKind.Sprite:
                    return typeof(SpriteMember);
                case MemberKind.Audio:
                    return typeof(AudioMember);
                case MemberKind.Function:
                    return typeof(FunctionMember);
                case MemberKind.NSFunction:
                    return typeof(NSFunctionMember);
                case MemberKind.FunctionRef:
                    return typeof(FunctionRefMember);
                case MemberKind.NSDelegate:
                    return typeof(DelegateMember);
                case MemberKind.NSAction:
                    return typeof(ActionMember);
                case MemberKind.Variant:
                    return typeof(VariantMember);
                case MemberKind.Vector2:
                    return typeof(Vector2Member);
                case MemberKind.Vector2Int:
                    return typeof(Vector2IntMember);
                case MemberKind.Vector3:
                    return typeof(Vector3Member);
                case MemberKind.Vector3Int:
                    return typeof(Vector3IntMember);
                case MemberKind.Color:
                    return typeof(ColorMember);
                case MemberKind.Decimal:
                    return typeof(DecimalMember);
                case MemberKind.Generic:
                    return typeof(GenericMember);
                default:
                    return null;
            }
        }
    }
}
