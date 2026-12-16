// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace NeoCompose.Runtime.Json
{
    /// <summary>
    /// Class declaration. Mirrors the TS-side <c>INeoSchemaClass</c>.
    /// The <see cref="schema"/> field is the wire-form
    /// <c>Record&lt;string, string&gt;</c> mapping each schema key to
    /// the member id that backs it.
    /// </summary>
    public class NeoSchemaClass
    {
        public string id = null!;
        public string projectId = null!;
        public string name = null!;
        public Dictionary<string, string> schema = null!;
        public string[]? schemaKeyOrder;
        /// <summary>
        /// Optional inheritance — when set, names another class id
        /// whose schema is extended by this class. Mirrors the TS-side
        /// <c>extendsClassId?</c>.
        /// </summary>
        public string? extendsClassId;
        /// <summary>
        /// Interface constructions declared by this class, in source order
        /// (P127 §4.7). Implemented interfaces inherited through
        /// <see cref="extendsClassId"/> are not repeated here. A generic
        /// interface's arguments bind each param to a forward of this class's
        /// own param, or a closed Member binding (P113 §4.4).
        /// </summary>
        [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
        public List<InterfaceConstruction>? implementsInterfaces;
        [Newtonsoft.Json.JsonProperty("uiVisibility", NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
        private NeoClassVisibilityKind? uiVisibility;
        [Newtonsoft.Json.JsonProperty("modifier", NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
        private NeoClassModifierKind? modifier;

        /// <summary>Evaluator cache: the runtime type of this class's rows when it declares no generic params.</summary>
        [Newtonsoft.Json.JsonIgnore]
        internal TypeBinding? rowType;

        [Newtonsoft.Json.JsonIgnore]
        public NeoClassVisibilityKind UiVisibility
        {
            get => uiVisibility ?? NeoClassVisibilityKind.Visible;
            set => uiVisibility = value;
        }

        [Newtonsoft.Json.JsonIgnore]
        public bool IsAbstract => Modifier == NeoClassModifierKind.Abstract || Modifier == NeoClassModifierKind.Closed;

        [Newtonsoft.Json.JsonIgnore]
        public NeoClassModifierKind Modifier
        {
            get => modifier ?? NeoClassModifierKind.Open;
            set => modifier = value;
        }

        [Newtonsoft.Json.JsonIgnore]
        internal NeoClassVisibilityKind? DeclaredUiVisibility
        {
            get => uiVisibility;
            set => uiVisibility = value;
        }

        [Newtonsoft.Json.JsonIgnore]
        internal NeoClassModifierKind? DeclaredModifier
        {
            get => modifier;
            set => modifier = value;
        }

        /// <summary>
        /// Optional system metadata emitted for protected authoring classes.
        /// Contract 3.4 identifies the protection rule with <c>kind</c>; world
        /// runtime validation additionally reads <c>worldKind</c> from this
        /// object, including through class ancestry.
        /// </summary>
        public JObject? system;
        /// <summary>
        /// Storage placement constraint. Absent means
        /// <see cref="NeoMemberStorage.Inherit"/> and resolves through
        /// <see cref="extendsClassId"/>.
        /// </summary>
        [Newtonsoft.Json.JsonProperty(DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore)]
        public NeoMemberStorage allowedStorage;
        /// <summary>
        /// Ordered generic parameter declarations
        /// (specs/class-generics.md Decision 2). Absent/empty means a
        /// non-generic class.
        /// </summary>
        public List<GenericParamDeclaration>? genericParams;
        /// <summary>
        /// Present iff <see cref="extendsClassId"/> references a class with
        /// unbound generics in scope: how each parent-scope param is
        /// implemented, keyed by that param's id (Decision 4). Immutable
        /// after creation (re-binding is a migration, not an edit). Each is a
        /// P127 §12.1 type argument: a closed type or a forwarded parameter.
        /// </summary>
        [Newtonsoft.Json.JsonConverter(typeof(TypeArgumentsConverter))]
        public Dictionary<string, TypeBinding>? extendsGenericBindings;
        /// <summary>
        /// P43 §6.3 — ordered ids of this class's declared constructors, in
        /// declaration order. Absent/empty means the class declares none, in
        /// which case <c>new()</c> keeps its member-initializers-only meaning
        /// (§6.1.2). Constructors are <b>not</b> inherited, so a subclass's
        /// list never repeats its base's; a subclass reaches its base's only
        /// through a <c>: base(...)</c> clause on a constructor it declares.
        /// This array is authoritative for membership and order — the
        /// constructor record's own class edge is a redundant projection
        /// (§6.2.1), and <see cref="NeoClient"/> asserts the two agree.
        /// </summary>
        public string[]? constructorIds;
        /// <summary>
        /// P49 §1.1 — the derived id of this class's required constructor: the
        /// parameter list authored on the class header rather than as a member.
        /// Absent means the class declares none, in which case the implicit
        /// <c>new()</c> stays available.
        ///
        /// <para>Held apart from <see cref="constructorIds"/> because the two
        /// are mutually exclusive — a required constructor is the class's only
        /// way in (§1.3) — and because the required constructor is reached by
        /// this field alone, never by the ordered list. The record itself is an
        /// ordinary constructor record with the same head and the same
        /// validation; <see cref="NeoClient"/> is what enforces that the two
        /// fields never both carry ids.</para>
        /// </summary>
        public string? requiredConstructorId;
        /// <summary>
        /// P48 §2.2 — the member id a concrete class names with
        /// <c>@settings(target: Class.Member)</c>: the member of its bound
        /// <c>TChild</c> that a segment track writes each applied frame.
        /// Mirrors the TS-side <c>INeoSchemaClassBase.targetMemberId</c>.
        ///
        /// <para>Class-level rather than a row field on purpose: the write
        /// target is schema metadata, so it is statically validatable and the
        /// timeline knows a lane's value kind without resolving anything.
        /// Resolved through <c>extendsClassId</c> — a project's own subclass of
        /// <c>NeoSpriteAnimationSegmentTrack</c> inherits the target rather
        /// than restating it.</para>
        /// </summary>
        public string? targetMemberId;
        public NeoTimestamp createdAt;
        public NeoTimestamp updatedAt;
    }
}
