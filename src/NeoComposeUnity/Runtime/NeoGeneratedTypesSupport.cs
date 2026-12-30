// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Member = NeoCompose.Runtime.Json.Member;

namespace NeoCompose.Runtime
{
    /// <summary>A generated class with a public string Name, including computed names.</summary>
    public interface INeoNamedValue
    {
        string? NeoName
        {
            get;
        }
    }

    internal readonly struct NeoGeneratedConstructorDictionaryEntry
    {
        internal NeoGeneratedConstructorDictionaryEntry(
            object? key,
            object? value)
        {
            Key = key;
            Value = value;
        }

        internal object? Key
        {
            get;
        }
        internal object? Value
        {
            get;
        }
    }

    /// <summary>
    /// Ownership-qualified reference captured from a generated wrapper or a
    /// NeoScript row-backed value. Stable ids can coexist in Session and Save,
    /// so constructor attachment must not rediscover ownership from the id
    /// after the caller has already selected a concrete value.
    /// </summary>
    internal readonly struct NeoConstructorValueReference
    {
        internal NeoConstructorValueReference(
            string valueId,
            NeoValueOwnership? ownership)
        {
            this.valueId = valueId;
            this.ownership = ownership;
        }

        internal string valueId
        {
            get;
        }
        internal NeoValueOwnership? ownership
        {
            get;
        }
    }

    /// <summary>
    /// Non-generic bridge used by generated dictionary views so constructor
    /// materialization does not need reflection for the common
    /// <c>NeoDictionary&lt;T&gt;</c> path.
    /// </summary>
    internal interface INeoGeneratedConstructorDictionary
    {
        IEnumerable<NeoGeneratedConstructorDictionaryEntry>
            EnumerateGeneratedConstructorEntries();
    }

    /// <summary>
    /// Stable generated-constructor argument descriptor. Generated facades
    /// identify each supplied value by both merged schema key and member id
    /// so stale generated code fails before any value rows are published.
    /// </summary>
    public sealed class NeoGeneratedConstructorValue
    {
        public string schemaKey
        {
            get;
        }
        public string memberId
        {
            get;
        }
        public object? value
        {
            get;
        }

        public NeoGeneratedConstructorValue(
            string schemaKey,
            string memberId,
            object? value)
        {
            this.schemaKey = schemaKey
                ?? throw new ArgumentNullException(nameof(schemaKey));
            this.memberId = memberId
                ?? throw new ArgumentNullException(nameof(memberId));
            this.value = value;
        }
    }

    /// <summary>
    /// P43 §8 — one argument of a generated C# constructor, matched to a
    /// declared NeoScript parameter <b>by name</b>. Named rather than
    /// positional because NeoScript overload resolution is name-first
    /// (§6.1.1) and because a generated signature must stay readable when a
    /// later overload reorders parameters.
    /// </summary>
    public sealed class NeoDeclaredConstructorArgument
    {
        public string name
        {
            get;
        }
        public object? value
        {
            get;
        }

        public NeoDeclaredConstructorArgument(string name, object? value)
        {
            this.name = name
                ?? throw new ArgumentNullException(nameof(name));
            this.value = value;
        }
    }

    /// <summary>
    /// Marks a C# enum as a Neo enum. <see cref="Options"/> is the static class
    /// that converts it to and from option ids, through a
    /// <c>FromOptionId(string)</c> method and an <c>OptionId(this TEnum)</c>
    /// extension. The generated project registers both conversions directly.
    /// </summary>
    [AttributeUsage(AttributeTargets.Enum)]
    public sealed class NeoEnumAttribute : Attribute
    {
        public NeoEnumAttribute(Type options)
        {
            Options = options ?? throw new ArgumentNullException(nameof(options));
        }

        public Type Options
        {
            get;
        }
    }

    /// <summary>Boxed option conversions and lazy codec initialization for one enum type.</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public abstract class NeoEnumBindings
    {
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, NeoEnumBindings> options = new();

        static NeoEnumBindings() =>
            NeoEnumOptions<System.Globalization.DigitShapes>.Register(NeoDigitShapesOptions.FromOptionId, NeoDigitShapesOptions.OptionId);

        private protected NeoEnumBindings()
        {
        }

        internal abstract string ToId(object value);
        internal abstract object FromId(string id);
        internal abstract void BindScalar();
        internal abstract void BindOptional();
        internal abstract void BindSet();
        internal abstract void BindSelectedSet();
        internal abstract void BindBox();

        internal static NeoEnumBindings? For(Type type) => options.TryGetValue(type, out var bindings) ? bindings : null;

        internal static void Add(Type type, NeoEnumBindings bindings) => options[type] = bindings;
    }

    /// <summary>Typed option conversions shared by boxed values and generic slots.</summary>
    public sealed class NeoEnumOptions<TEnum> : NeoEnumBindings where TEnum : struct, System.Enum
    {
        internal readonly Func<string, TEnum> From;
        internal readonly Func<TEnum, string> To;

        private NeoEnumOptions(Func<string, TEnum> from, Func<TEnum, string> to)
        {
            From = from ?? throw new ArgumentNullException(nameof(from));
            To = to ?? throw new ArgumentNullException(nameof(to));
        }

        internal static NeoEnumOptions<TEnum>? Current => (NeoEnumOptions<TEnum>?)For(typeof(TEnum));

        public static void Register(Func<string, TEnum> from, Func<TEnum, string> to) =>
            Add(typeof(TEnum), new NeoEnumOptions<TEnum>(from, to));

        internal override string ToId(object value) => To((TEnum)value);
        internal override object FromId(string id) => From(id);
        internal override void BindScalar() => NeoGenericBindings.BindScalar<TEnum>();
        internal override void BindOptional() => NeoGenericBindings.BindOptional<TEnum>();
        internal override void BindSet() => NeoGenericBindings.BindSet<TEnum>();
        internal override void BindSelectedSet() => NeoGenericBindings.BindSelectedSet<TEnum>();
        internal override void BindBox() =>
            NeoGeneratedTypesSupport.RegisterBoxViews<NeoReadOnlyEnumSet<TEnum>, NeoEnumSet<TEnum>>(typeof(NeoEnumSet<>), typeof(TEnum));
    }

    /// <summary>
    /// Option ids a Neo enum's members do not declare, such as an option
    /// deleted with "keep orphaned" while data still selects it. Each id gets
    /// a deterministic negative FNV-1a number, so it round-trips through
    /// <c>FromOptionId</c> and <c>OptionId</c> and lands in a <c>switch</c>'s
    /// <c>default</c> arm. The numbers match NeoScript. Colliding ids share a CLR value; the first
    /// id read is retained for reverse conversion.
    /// </summary>
    /// <remarks>
    /// Modded options would take this same path: a mod's ids are unknown until
    /// runtime, and a C# enum holds any number. A mod-aware version would also
    /// carry each id's text so <c>TextId</c> could resolve it.
    /// </remarks>
    public static class NeoUndeclaredEnumOptions<TEnum>
        where TEnum : struct, System.Enum
    {
        private static readonly object gate = new object();
        private static readonly Dictionary<string, TEnum> values = new Dictionary<string, TEnum>();
        private static readonly Dictionary<TEnum, string> optionIds = new Dictionary<TEnum, string>();

        public static TEnum FromOptionId(string optionId)
        {
            if (optionId is null)
                throw new ArgumentNullException(nameof(optionId));
            lock (gate)
            {
                if (values.TryGetValue(optionId, out var known))
                    return known;
                var value = (TEnum)System.Enum.ToObject(typeof(TEnum), NeoScript.Hashing.NeoEnums.OrphanValue(optionId));
                values.Add(optionId, value);
                if (!optionIds.ContainsKey(value))
                    optionIds.Add(value, optionId);
                return value;
            }
        }

        public static string OptionId(TEnum value)
        {
            lock (gate)
            {
                if (optionIds.TryGetValue(value, out var optionId))
                    return optionId;
            }
            throw new InvalidOperationException(
                $"{NeoDiagnostic.NameOf(typeof(TEnum))} declares no option for this value, and no option id was read for it.");
        }
    }

    /// <summary>
    /// Shared helper methods used by web-generated C# facade classes.
    /// Kept in the SDK runtime so generated files only contain
    /// project-specific schema wrappers.
    /// </summary>
    public static partial class NeoGeneratedTypesSupport
    {
        /// <summary>
        /// Returns the persisted Neo binding carried by a typed delegate from
        /// a generated member getter. Used by generated static setters when a
        /// value row must be materialized before the assignment is applied.
        /// </summary>
        public static NeoDelegateValue? DelegateValue(Delegate? value) =>
            NeoMemberDelegate.PersistedBindingOf(value);

        // A C# method group carries the actual override and receiver. Inspect
        // only methods that are subscribed, once each, without instantiating
        // every possible receiver or building a project-wide method table.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<System.Reflection.MethodInfo, NeoMemberMethodAttribute> listenerStamps = new();

        /// <summary>
        /// Resolves the listener a C# <c>+=</c> supplied to the member target
        /// NeoScript's <c>+=</c> lowers to (P62 §5.2), so identity,
        /// deduplication and removal are byte-identical across the two
        /// languages.
        ///
        /// <para>A method group over a generated member carries exactly the
        /// two facts a target needs: the delegate's
        /// <see cref="Delegate.Target"/> is the generated instance, which
        /// knows its own <c>valueId</c> (a static member method has none, and
        /// maps to null), and its <see cref="Delegate.Method"/> is stamped
        /// with <see cref="NeoMemberMethodAttribute"/>. A delegate previously
        /// read from an <c>NSDelegate</c> member resolves through the
        /// persisted-bindings table instead. Anything else — a lambda, a
        /// native method group, a combined multicast delegate — throws here,
        /// at the subscribing line, rather than silently at invoke.</para>
        /// </summary>
        /// <param name="ownerValueId">
        /// The row that owns the action being subscribed, when the caller
        /// knows it. A target resolving to that row is stored with a null
        /// <c>valueId</c>, the identity NeoScript mints for the same
        /// subscription; pass null to keep the resolved row id verbatim.
        /// </param>
        public static NeoDelegateValue ListenerTargetOf(
            Delegate listener,
            string? ownerValueId = null)
        {
            if (listener is null)
            {
                throw new NeoActionListenerException(
                    "Cannot subscribe a null listener to an NSAction member. A listener must be a generated Neo member method or a Neo-obtained delegate.");
            }
            if (listener.GetInvocationList().Length != 1)
            {
                throw new NeoActionListenerException(
                    "Cannot subscribe a combined multicast delegate to an NSAction member; subscribe each Neo member method on its own so every listener keeps a removable identity.");
            }
            // A null stamp is cached too, for delegates read from a slot or supplied by a host.
            var stamp = listenerStamps.GetValue(listener.Method, static method =>
                (NeoMemberMethodAttribute)Attribute.GetCustomAttribute(method, typeof(NeoMemberMethodAttribute))!); // neo-terminology-audit: allow-line legacy-attribute-domain-word -- CLR metadata on a subscribed C# method group.
            if (stamp is not null)
            {
                return OwnerCanonicalListener(
                    new NeoDelegateValue
                    {
                        memberId = stamp.memberId,
                        valueId = ListenerValueIdOf(listener, stamp.memberId),
                    },
                    ownerValueId);
            }
            NeoDelegateValue? persisted = PersistedListenerBindingOf(listener);
            if (persisted is not null && persisted.IsMemberTarget)
            {
                return OwnerCanonicalListener(persisted, ownerValueId);
            }
            if (persisted is not null)
            {
                throw new NeoActionListenerException(
                    $"Delegate '{NeoDiagnostic.NameOf(listener.Method)}' was read from an NSDelegate member holding a closure, which has no identity to deduplicate or remove by. Subscribe the NSDelegate member itself so the action indirects through it.");
            }
            throw new NeoActionListenerException(
                $"Delegate '{NeoDiagnostic.NameOf(listener.Method)}' is not a Neo listener. A listener must be a generated Function/NSFunction method group or a delegate obtained from Neo data — a native lambda has no data representation and cannot be persisted as a subscription.");
        }

        /// <summary>
        /// Identity check behind a generated action property's setter
        /// (P62 §5.2). <c>obj.OnX += h</c> compiles to get →
        /// <c>operator+</c> → set, and the operator returns the same
        /// instance, so the only legal assignment is the member's own live
        /// action; every other one is a reassignment of a listener set that
        /// is subscribed to, never replaced.
        /// </summary>
        public static void RequireSameAction(
            object? value,
            NeoActionBase expected,
            string memberLabel)
        {
            if (expected is null)
            {
                throw new ArgumentNullException(
                    nameof(expected),
                    $"'{memberLabel}' has no bound action to compare against; the generated getter always returns one.");
            }
            if (value is null)
            {
                throw new NeoActionReassignmentException(
                    $"'{memberLabel}' cannot be assigned null. An NSAction member's rest state is an empty listener set, so subscribe with += and unsubscribe with -=.");
            }
            if (!ReferenceEquals(value, expected))
            {
                // Reference identity is the whole check (§5.2). `obj.OnX += h`
                // compiles to get → operator+ → set and the operator returns
                // the very instance the getter handed out, so anything else —
                // another row's action, another member's action, a stale
                // instance — is a reassignment of a listener set that is
                // subscribed to, never replaced. `memberLabel` is error text
                // only; comparing names would reject a member whose display
                // name and schema key differ, which is ordinary.
                throw new NeoActionReassignmentException(
                    $"'{memberLabel}' was assigned an action other than its own. Actions subscribe with += and -=; they are never reassigned from one member or row to another.");
            }
        }

        private static string? ListenerValueIdOf(Delegate listener, string memberId)
        {
            // A static generated member method has no receiver, which is the
            // declaration-default target: valueId null.
            if (listener.Target is null)
                return null;
            if (listener.Target is NeoGeneratedClassValue generated)
            {
                return generated.valueId;
            }
            throw new NeoActionListenerException(
                $"Method group for Neo member '{memberId}' is bound to a '{NeoDiagnostic.NameOf(listener.Target)}' receiver rather than a generated Neo value, so it has no valueId to subscribe with.");
        }

        /// <summary>
        /// Canonicalizes a listener identity against the row that owns the
        /// action being subscribed (P62 §5.2). A target resolving to that
        /// very row is spelled with a null <c>valueId</c> — byte-identical to
        /// what NeoScript's <c>this.OnX += this.Handler</c> and an authored
        /// <c>= [Handler]</c> default lower to — so identity, deduplication
        /// and removal are interchangeable across the two languages. A
        /// genuinely foreign row keeps its id.
        /// </summary>
        private static NeoDelegateValue OwnerCanonicalListener(
            NeoDelegateValue target,
            string? ownerValueId)
        {
            if (target.valueId is null)
                return target;
            if (ownerValueId is null)
                return target;
            if (!string.Equals(target.valueId, ownerValueId, StringComparison.Ordinal))
            {
                return target;
            }
            return new NeoDelegateValue
            {
                memberId = target.memberId,
                valueId = null,
            };
        }

        /// <summary>
        /// Probes the delegate persisted-bindings table without adopting its
        /// throw: an unseen method group is the common case here (it resolves
        /// through the attribute path), and the failure this helper's callers <!-- neo-terminology-audit: allow-line legacy-attribute-domain-word -- "attribute path" is dispatch via the C# [NeoMemberMethod] attribute, not a Neo domain concept -->
        /// must raise is <see cref="NeoActionListenerException"/>, not the
        /// delegate setter's serialization error.
        /// </summary>
        private static NeoDelegateValue? PersistedListenerBindingOf(Delegate listener)
        {
            try
            {
                return NeoMemberDelegate.PersistedBindingOf(listener);
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        private sealed class ConstructorSchemaCache
        {
            internal readonly object gate = new();
            internal readonly Dictionary<ConstructorRecord, bool> baseReadsThis = new();
            // By compiled initializer: whether it reads a constructor parameter.
            internal readonly Dictionary<FunctionWithReturnType, bool> initializerReadsParameter = new();
            internal readonly Dictionary<string, IList<MergedSchemaEntry>>
                mergedSchemas = new();
            internal readonly Dictionary<
                string,
                IReadOnlyDictionary<string, NeoGenericEnvEntry>>
                genericEnvironments = new();
            internal readonly Dictionary<
                ConstructorMetadataCacheKey,
                RuntimeConstructorMetadata> emptyFieldMetadata = new();
            internal readonly Dictionary<string, RuntimeClassPlan>
                classPlans = new();
            internal readonly Dictionary<(string, GenericBindingsKey), RuntimeClassPlan> constructedClassPlans = new();
            // By construction IR type argument: the descriptor member it names.
            internal readonly Dictionary<TypeInfo, string> descriptorMemberIds = new();
            internal readonly Dictionary<string, DetachedClassPlan?>
                detachedPlans = new();
            // Construction IR is immutable and its value-free validation reads
            // only the schema, so each construction site resolves once.
            internal readonly Dictionary<object, object> resolvedSites = new();
            // By the stored replay's class shape and constructor id: its last
            // resolution and the argument names it was made for.
            internal readonly Dictionary<
                (string classId, MemberKind type, bool required, string? constructorId),
                (string[] argumentNames, NeoResolvedDeclaredConstructor resolved)>
                storedReplayConstructors = new();
            // By declaration identity: whether its declared value is shared.
            internal readonly Dictionary<string, bool> constantMembers = new(StringComparer.Ordinal);
            // By class id: whether an instance can own an Immutable member.
            internal readonly Dictionary<string, bool> mayOwnImmutable = new(StringComparer.Ordinal);
        }

        /// <summary>
        /// A construction site's last resolution and the schema resolution it
        /// was made under, held on the site so a repeat construction skips the
        /// per-client table. The table still serves a site other clients share.
        /// Sites that construct under a replayed class context must not use
        /// the cache: that context changes the answer.
        /// </summary>
        internal sealed class ResolvedSite
        {
            internal readonly object schemaResolution;
            internal readonly object resolved;

            internal ResolvedSite(object schemaResolution, object resolved)
            {
                this.schemaResolution = schemaResolution;
                this.resolved = resolved;
            }
        }

        internal static bool TryGetResolvedSite<T>(NeoClient client, object site, out T resolved) where T : class
        {
            ConstructorSchemaCache cache = ConstructorSchemaCaches.GetOrCreateValue(client);
            object? cached;
            lock (cache.gate)
                cache.resolvedSites.TryGetValue(site, out cached);
            resolved = (cached as T)!;
            return resolved is not null;
        }

        /// <summary>
        /// <see cref="TryGetResolvedSite{T}(NeoClient, object, out T)"/> through
        /// the site's own <paramref name="inline"/> slot first. The client
        /// that fills the slot clears it when it is disposed.
        /// </summary>
        internal static bool TryGetResolvedSite<T>(NeoClient client, ISchemaResolutionSite site, ref ResolvedSite? inline, out T resolved) where T : class
        {
            if (inline is { } held
                && ReferenceEquals(held.schemaResolution, client.SchemaResolution)
                && held.resolved is T hit)
            {
                resolved = hit;
                return true;
            }
            if (!TryGetResolvedSite(client, site, out resolved))
                return false;
            SetResolvedSite(client, site, ref inline, resolved);
            return true;
        }

        internal static void CacheResolvedSite(NeoClient client, object site, object resolved)
        {
            ConstructorSchemaCache cache = ConstructorSchemaCaches.GetOrCreateValue(client);
            lock (cache.gate)
                cache.resolvedSites[site] = resolved;
        }

        internal static void CacheResolvedSite(NeoClient client, ISchemaResolutionSite site, ref ResolvedSite? inline, object resolved)
        {
            CacheResolvedSite(client, site, resolved);
            SetResolvedSite(client, site, ref inline, resolved);
        }

        private static void SetResolvedSite(NeoClient client, ISchemaResolutionSite site, ref ResolvedSite? inline, object resolved)
        {
            bool replaced = inline is null || !ReferenceEquals(inline.schemaResolution, client.SchemaResolution);
            inline = new ResolvedSite(client.SchemaResolution, resolved);
            if (replaced)
                client.RememberSchemaResolutionSite(site);
        }

        internal sealed class RuntimeClassPlan
        {
            internal DetachedClassPlan? clonePlan;
            // Keep declaration order for initializers. The list holds the
            // resolved declarations, never their evaluated defaults.
            internal List<(MergedSchemaEntry entry, Member member)> stored = null!;
            internal IList<MergedSchemaEntry> schema = null!;
            internal IReadOnlyDictionary<string, NeoGenericEnvEntry> genericEnv =
                null!;
            internal Dictionary<string, MergedSchemaEntry> schemaByKey = null!;
            internal Dictionary<string, Member> membersBySchemaKey = null!;
            internal ClassMember factoryMember = null!;
            // Stored members with a default or initializer: a capacity hint
            // that spares an instance's field dictionary its regrowth.
            internal int defaultedMemberCount;
        }

        private readonly struct ConstructorMetadataCacheKey :
            IEquatable<ConstructorMetadataCacheKey>
        {
            internal ConstructorMetadataCacheKey(
                ClassTypeInfo classTypeInfo,
                bool requireSuppliedRequiredFields,
                bool replayStoredInstance)
            {
                this.replayStoredInstance = replayStoredInstance;
                classId = classTypeInfo.classId;
                type = classTypeInfo.type;
                required = classTypeInfo.required;
                this.requireSuppliedRequiredFields =
                    requireSuppliedRequiredFields;
            }

            private readonly string classId;
            private readonly MemberKind type;
            private readonly bool required;
            private readonly bool requireSuppliedRequiredFields;
            private readonly bool replayStoredInstance;

            public bool Equals(ConstructorMetadataCacheKey other) =>
                classId == other.classId
                && replayStoredInstance == other.replayStoredInstance
                && type == other.type
                && required == other.required
                && requireSuppliedRequiredFields
                    == other.requireSuppliedRequiredFields;

            public override bool Equals(object? obj) =>
                obj is ConstructorMetadataCacheKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = classId?.GetHashCode() ?? 0;
                    hash = (hash * 397) ^ (int)type;
                    hash = (hash * 397) ^ required.GetHashCode();
                    hash = (hash * 397) ^ replayStoredInstance.GetHashCode();
                    return (hash * 397)
                        ^ requireSuppliedRequiredFields.GetHashCode();
                }
            }
        }

        // NeoClient already treats schema inheritance and generic binding
        // resolution as stable after their first per-client lookup. Constructor-
        // heavy animation data commonly creates the same handful of runtime
        // classes hundreds of times, so extend that cache boundary to the
        // constructor-specific merged plan. Weak keys retain no disposed client.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<
            NeoClient,
            ConstructorSchemaCache> ConstructorSchemaCaches = new();

        internal sealed class RuntimeConstructorField
        {
            internal string schemaKey = null!;
            internal string memberId = null!;
            internal object? value;

            private DetachedClassPlan? owner;
            private int slot;
            private bool optionalSprite;
            private bool required;

            // The field buffer belongs to one constructor site. Rebind the
            // offsets when a different client supplies its own class plan.
            internal int ResolveSlot(DetachedClassPlan plan, out bool omit)
            {
                if (!ReferenceEquals(owner, plan))
                {
                    var member = plan.runtimePlan.membersBySchemaKey[schemaKey];
                    slot = plan.slotByKey.TryGetValue(schemaKey, out var index) ? index : -1;
                    optionalSprite = member is SpriteMember sprite && sprite.Requirement != NeoMemberRequirementKind.Required
                        && sprite.defaultValue?.value is null && InitializerOf(sprite) is null;
                    required = RequiresRuntimeConstructorArgument(member);
                    owner = plan;
                }
                omit = value == null && optionalSprite;
                return value == null && required ? -1 : slot;
            }
            // P130 §4: whether evaluating the value read mutable state.
            internal bool readMutable;
        }

        /// <summary>
        /// A construction site's reusable evaluated fields and argument
        /// values. A construction reads them only until it returns, so one
        /// set serves every construction at the site but a reentrant one,
        /// which <see cref="TryRent"/> turns away to build its own.
        /// </summary>
        internal sealed class ConstructionSiteBuffers
        {
            private RuntimeConstructorField[]? fields;
            private object?[]? arguments;
            private bool inUse;

            internal bool TryRent()
            {
                if (inUse)
                    return false;
                inUse = true;
                return true;
            }

            internal RuntimeConstructorField[] Fields(FunctionClassConstructorField[] siteFields) =>
                fields ??= NewFields(siteFields);

            internal object?[] Arguments(NeoResolvedDeclaredConstructor resolved)
            {
                object?[] values = resolved.ArgumentValues(arguments);
                if (!ReferenceEquals(values, arguments))
                    arguments = values;
                return values;
            }

            /// <summary>Releases the last construction's values, then the rent.</summary>
            internal void Return()
            {
                if (fields is not null)
                {
                    for (int i = 0; i < fields.Length; i++)
                        fields[i].value = null;
                }
                // A constant null store skips the store barrier, and a site's
                // few arguments clear faster in a loop than through a span.
                if (arguments is not null)
                {
                    for (int i = 0; i < arguments.Length; i++)
                        arguments[i] = null;
                }
                inUse = false;
            }

            internal static RuntimeConstructorField[] NewFields(FunctionClassConstructorField[] siteFields)
            {
                if (siteFields.Length == 0)
                    return Array.Empty<RuntimeConstructorField>();
                var created = new RuntimeConstructorField[siteFields.Length];
                for (int i = 0; i < created.Length; i++)
                {
                    created[i] = new RuntimeConstructorField
                    {
                        schemaKey = siteFields[i].schemaKey,
                        memberId = siteFields[i].memberId,
                    };
                }
                return created;
            }
        }

        internal sealed class RuntimeConstructorMetadata
        {
            internal bool replayStoredInstance;
            internal Dictionary<string, Member> membersBySchemaKey = null!;
            internal IReadOnlyDictionary<string, NeoGenericEnvEntry> genericEnv = null!;
            internal RuntimeClassPlan classPlan = null!;
            // The class's construction frame label and detached plan, kept
            // with the resolution that already lives as long as the schema.
            internal string? frameLabel;
            internal NeoScript.NSGetterEvaluator.Context.CallFrameStack?[]? constructionFrames;
            private object? detachedPlan;
            private static readonly object NoDetachedPlan = new();

            internal DetachedClassPlan? DetachedPlan(NeoClient client, string classId)
            {
                object? plan = detachedPlan;
                if (plan is null)
                    detachedPlan = plan = (object?)ResolveDetachedClassPlan(client, classId) ?? NoDetachedPlan;
                return plan as DetachedClassPlan;
            }
        }

        internal readonly struct RuntimeConstructedClassValue
        {
            internal RuntimeConstructedClassValue(
                ObjectMemberValue value,
                ClassMember member,
                NeoValueOwnership ownership = NeoValueOwnership.Session)
            {
                this.value = value;
                this.member = member;
                this.ownership = ownership;
            }

            /// <summary>The store that holds the finished row: Session, unless the constructor placed <c>this</c> elsewhere.</summary>
            internal NeoValueOwnership ownership
            {
                get;
            }

            internal ObjectMemberValue value
            {
                get;
            }
            internal ClassMember member
            {
                get;
            }
        }

        /// <summary>
        /// P43 §7.2.3 — maximum nesting of class construction. Matches the
        /// NSFunction runtime's <c>MaxCallableDepth</c> so a graph that
        /// compiles also constructs, and is counted on its own stack because
        /// construction recurses through member initializers and base
        /// constructors rather than through NSFunction calls.
        /// </summary>
        internal const int MaxConstructionDepth = 64;

        /// <summary>
        /// P43 §7.2.3 — opens one construction frame on
        /// <paramref name="ctx"/>, enforcing the depth cap BEFORE anything is
        /// materialized. Mirrors <c>pushConstructionFrame</c> in
        /// evaluateNSGetter.ts one for one, including the label vocabulary
        /// (a class name for a construction, <c>"&lt;member&gt; initializer"</c>
        /// for a computed default), so the two runtimes trip at the same
        /// nesting on the same graph and print the same chain.
        /// </summary>
        internal static int EnterConstructionFrame(
            NeoScript.NSGetterEvaluator.Context ctx,
            string label,
            object? receiver)
        {
            CheckConstructionDepth(ctx, label);
            return ctx.EnterConstruction(label, receiver);
        }

        /// <param name="siteFrames">The construction site's frames, so a hot site skips the frame search.</param>
        internal static int EnterConstructionFrame(
            NeoScript.NSGetterEvaluator.Context ctx,
            string label,
            ref NeoScript.NSGetterEvaluator.Context.CallFrameStack?[]? siteFrames)
        {
            CheckConstructionDepth(ctx, label);
            return ctx.EnterConstruction(label, ref siteFrames);
        }

        private static void CheckConstructionDepth(NeoScript.NSGetterEvaluator.Context ctx, string label)
        {
            if (ctx.constructionStack.Count >= MaxConstructionDepth)
            {
                var chain = new List<string>(ctx.constructionStack) { label };
                // Worded exactly like the TypeScript evaluator's cap: the
                // shared P43 parity fixture asserts this text on both runtimes,
                // so a divergence here is a divergence in the gate itself.
                throw new NeoScript.NSGetterRuntimeError(
                    $"Class construction depth exceeded {MaxConstructionDepth} frames: {string.Join(" -> ", chain)}.");
            }
        }

        /// <summary>
        /// Per-construction state shared by the whole default-materialization
        /// recursion. It replaces the bare <c>classStack</c> that used to be
        /// threaded through those methods, because P43 gives them two more
        /// things to carry: the evaluation context an <c>init</c>-backed
        /// default is evaluated on, and the reference-ownership map an
        /// initializer's product is attached through.
        /// </summary>
        internal sealed class InitializedListenerOccurrence
        {
            internal Member Member = null!;
            internal MemberValueBase Source = null!;
            internal string ValueId = null!;
            internal Dictionary<string, string> ClonedIds = new(StringComparer.Ordinal);
        }

        internal sealed class NeoConstructionScope
        {
            private NeoClient client;
            private readonly ConstructorChainArguments initializerArguments;
            private string? outermostClass;
            private HashSet<string>? innerClasses;
            private Dictionary<string, NeoValueOwnership>? referenceOwnership;
            internal Dictionary<string, InitializedListenerOccurrence>? listenerInitializers;
            // The authored row behind each attached initializer product, by dotted path.
            internal Dictionary<string, string>? initializerSources;
            private Func<object?, NeoConstructorValueReference?>? valueReference;
            private static readonly IReadOnlyDictionary<string, NeoValueOwnership> NoReferenceOwnership =
                new Dictionary<string, NeoValueOwnership>();
            internal bool ReplayDefaultRoot;
            private readonly string? constructedClassId;
            private NeoScript.NSGetterEvaluator.Context? evaluationContext;
            internal ObjectMemberValue? initializerReceiver;

            internal NeoConstructionScope(
                NeoClient client,
                NeoScript.NSGetterEvaluator.Context? evaluationContext,
                ConstructorChainArguments initializerArguments = default,
                string? constructedClassId = null)
            {
                this.client = client;
                this.evaluationContext = evaluationContext;
                this.initializerArguments = initializerArguments;
                this.constructedClassId = constructedClassId;
            }

            /// <summary>Rebinds a pooled scope to a new construction, keeping nothing from the last.</summary>
            internal void Rebind(NeoClient client, NeoScript.NSGetterEvaluator.Context? evaluationContext)
            {
                this.client = client;
                this.evaluationContext = evaluationContext;
                outermostClass = null;
                innerClasses?.Clear();
                referenceOwnership?.Clear();
                listenerInitializers?.Clear();
                initializerSources?.Clear();
            }

            internal void RecordInitializerSource(string path, string sourceId) =>
                (initializerSources ??= new(StringComparer.Ordinal))[path] = sourceId;

            /// <summary>
            /// Per-class recursion guard for literal defaults: false when
            /// <paramref name="classId"/> is already being created, so a class
            /// whose literal default graph contains itself is rejected by name.
            /// Most graphs nest no class, so the outermost needs no set.
            /// </summary>
            internal bool EnterClass(string classId)
            {
                if (outermostClass is null)
                {
                    outermostClass = classId;
                    return true;
                }
                return outermostClass != classId
                    && (innerClasses ??= new HashSet<string>()).Add(classId);
            }

            internal void ExitClass(string classId)
            {
                if (innerClasses?.Remove(classId) != true && outermostClass == classId)
                    outermostClass = null;
            }

            /// <summary>
            /// Ownership of every already-owned value an initializer or a
            /// supplied field attached, keyed by dotted path.
            /// <see cref="PrepareConstructedGraph"/> preflights and imports
            /// these after the staged graph passes shape validation.
            /// </summary>
            internal IReadOnlyDictionary<string, NeoValueOwnership> referenceOwnershipByPath =>
                (IReadOnlyDictionary<string, NeoValueOwnership>?)referenceOwnership ?? NoReferenceOwnership;

            internal void RecordReferenceOwnership(string path, NeoValueOwnership ownership)
            {
                (referenceOwnership ??= new Dictionary<string, NeoValueOwnership>())[path] = ownership;
            }

            internal NeoScript.NSGetterEvaluator.Context? ExistingEvaluationContext =>
                evaluationContext;

            /// <summary>
            /// The context initializer bodies evaluate on. When construction
            /// starts from generated C# rather than from inside a NeoScript
            /// frame there is no ambient context, so a minimal one is built
            /// from the client with <c>root</c> resolved exactly as an
            /// NSFunction invocation resolves it.
            /// </summary>
            internal NeoScript.NSGetterEvaluator.Context EvaluationContext
            {
                get
                {
                    if (evaluationContext is null)
                    {
                        var seed = new NeoScript.NSGetterEvaluator.Context(
                            client,
                            null,
                            null,
                            valueOwnership: NeoValueOwnership.Session);
                        evaluationContext = seed.WithRoot(
                            NeoScriptValueMarshaller.ResolveRoot(client, seed));
                    }
                    return evaluationContext;
                }
            }

            /// <summary>
            /// Resolves an initializer's product back to the row it created so
            /// it is attached through the ordinary constructor-reference funnel
            /// rather than copied field by field.
            /// </summary>
            internal Func<object?, NeoConstructorValueReference?> ValueReference =>
                valueReference ??= value => NeoScript.NSGetterEvaluator.ConstructorReferenceOf(
                    value,
                    EvaluationContext);

            internal bool IsAllocatedSessionRoot(string valueId) =>
                EvaluationContext.allocationTracker.IsAllocatedSessionRoot(valueId);

            /// <summary>
            /// Runs a computed default. The compiler enforces its static frame;
            /// B4's fallback lambdas capture the instance being constructed.
            ///
            /// <para>The body runs on its own construction frame (§7.2.3), the
            /// way <c>evaluateInitializerInContext</c> does on the TS side: an
            /// initializer that constructs is a construction step, and without
            /// its frame the two runtimes would cap at different nesting on the
            /// same graph.</para>
            /// </summary>
            internal object? EvaluateInitializer(
                Member member,
                InitializerBody init,
                IReadOnlyDictionary<string, NeoGenericEnvEntry>? genericEnv) =>
                NeoGeneratedTypesSupport.EvaluateInitializer(
                    client,
                    EvaluationContext,
                    initializerArguments,
                    constructedClassId,
                    member,
                    init,
                    genericEnv,
                    closureOwner: initializerReceiver);
        }

        /// <summary>
        /// <see cref="NeoConstructionScope.EvaluateInitializer"/> on a context
        /// the caller already has, without a scope to carry it.
        /// </summary>
        internal static object? EvaluateInitializer(
            NeoClient client,
            NeoScript.NSGetterEvaluator.Context initializerContext,
            in ConstructorChainArguments initializerArguments,
            string? constructedClassId,
            Member member,
            InitializerBody init,
            IReadOnlyDictionary<string, NeoGenericEnvEntry>? genericEnv,
            TypeBinding? staticConstruction = null,
            object? closureOwner = null)
        {
            if (init.compiled is null)
            {
                throw new InvalidOperationException(
                    $"Initializer for '{member.name}' has no compiled body. Run `neo pull` and `neo export`.");
            }
            // Calls remain statically bound by IR. Fallback lambdas need the
            // new instance even when a static helper invokes them immediately.
            int frame =
                EnterConstructionFrame(
                    initializerContext,
                    member.InitializerFrameLabel,
                    receiver: null);
            try
            {
                initializerContext.staticConstruction = staticConstruction;
                initializerContext.initializerClosureOwner = closureOwner;
                // A generic entry initializer constructs in its closed placement.
                initializerContext.initializerPlacement = member as ClassMember;
                // A construction naming the instance's `T` closes through it.
                initializerContext.initializerGenericEnv = genericEnv ?? NeoGenericResolution.EmptyEnv;
                object?[] arguments = Array.Empty<object?>();
                // Parameters are __this__, __root__, then the declaring constructor's arguments.
                int expected = Math.Max(0, (init.compiled.parameters?.Length ?? 0) - 2);
                if (expected > 0)
                {
                    string? owner = ResolveInitializerOwner(client, init, member, constructedClassId);
                    object?[]? scoped;
                    if (owner is null)
                    {
                        // No instance of the declaring class is being constructed,
                        // as when a stored row replays the defaults it omits.
                        scoped = DeclarationInitializerArguments(client, init, member, out owner);
                    }
                    else
                        initializerArguments.TryGet(owner, out scoped);
                    if (scoped is null)
                        throw new InvalidOperationException($"Initializer '{member.name}' cannot resolve its declaring constructor scope before member initialization.");
                    arguments = scoped;
                    if (arguments.Length != expected)
                        throw new InvalidOperationException($"Initializer '{member.name}' expected {expected} arguments in '{owner}', got {arguments.Length}.");
                }
                // The body binds its handlers in the construction frame
                // instead of forking for them.
                TypeInfo resultType = NeoScript.NSGetterEvaluator.CloseContextType(init.compiled.typeInfo, initializerContext);
                Variable[]? parameters = init.compiled.parameters;
                using var parameterTaint = NeoClient.MeasuresReads && arguments.Length > 0
                    ? NeoClient.BindParameterTaint(arguments, i => parameters![i + 2].id)
                    : default;
                object? result = NeoScript.NSGetterEvaluator.Evaluate(init.compiled, initializerContext, arguments, frame);
                NeoScriptExecutor.RequireStoredInterfaceValue(resultType, result, initializerContext, member.name);
                return result;
            }
            finally
            {
                initializerContext.ExitFunction(frame);
            }
        }

        public delegate object ReadOnlyClassFactory(
            NeoClient client,
            NeoMemberClass node);

        public delegate object WritableClassFactory(
            NeoClient client,
            NeoMemberClassWritable node);

        public static NeoValueWritePayload? Value<T>(T? value)
        {
            return NeoValueWritePayload.FromValue(value);
        }

        public static NeoValueWritePayload Value(int value) => NeoValueWritePayload.FromInt(value);

        public static NeoValueWritePayload Value(int? value) => NeoValueWritePayload.FromInt(value);

        public static NeoValueWritePayload Value(bool value) => NeoValueWritePayload.FromBool(value);

        public static NeoValueWritePayload Value(bool? value) => NeoValueWritePayload.FromBool(value);

        /// <summary>
        /// Builds a live member-id keyed static-member view. Generated
        /// properties call this from the active project singleton, so every
        /// access observes the current authored/Save/Session binding.
        /// </summary>
        public static NeoStaticBinding StaticBinding(
            NeoClient client,
            string memberId,
            NeoValueOwnership ownership)
        {
            NeoStaticBinding binding = client.StaticBinding(memberId);
            binding.RequireOwnership(ownership);
            return binding;
        }

        public static SpriteValue? SpriteValue(
            NeoClient client,
            Sprite? sprite,
            string? expectedTemplateId = null,
            string? memberName = null)
        {
            return sprite is null
                ? null
                : NeoAssetResolver.ValueForSprite(
                    client.assetDatabase,
                    sprite,
                    expectedTemplateId,
                    memberName);
        }

        /// <summary>
        /// Wrapper-typed sprite write funnel (P42 §4.1). Generated setters for
        /// Sprite members bind here now that the generated property type is
        /// <see cref="NeoSprite"/>: the wrapper already carries the
        /// addressable <c>fileId</c>/<c>sliceIndex</c> pair, so it is read
        /// directly rather than round-tripped through a resolved
        /// <see cref="UnityEngine.Sprite"/>, exactly as
        /// <c>SetColor</c>/<c>SetVector3</c> read their wrappers. Letting the
        /// <see cref="UnityEngine.Sprite"/> overload above win through the
        /// implicit conversion would regress twice: it throws for an
        /// unsynchronized asset on what is only a data write, and it discards
        /// <c>sliceIndex</c> whenever the sprite cannot be reverse-resolved.
        ///
        /// <para><b>Template validation is preserved.</b> Writing a sprite
        /// from the wrong sheet still throws. When the wrapper carries an
        /// addressable value the check runs against the asset-database entry
        /// for its <c>fileId</c> — no resolved <see cref="UnityEngine.Sprite"/>
        /// is needed, because the entry is what carries the template id. When
        /// the wrapper carries only a Unity sprite (the implicit
        /// <c>obj.Portrait = someUnitySprite</c> conversion, whose
        /// reverse-resolution is deliberately deferred to write time) the
        /// unchanged <c>NeoAssetResolver.ValueForSprite</c> path runs,
        /// including its untracked-sprite diagnostic.</para>
        /// </summary>
        public static SpriteValue? SpriteValue(
            NeoClient client,
            NeoReadOnlySprite? sprite,
            string? expectedTemplateId = null,
            string? memberName = null)
        {
            if (sprite is null)
                return null;

            // Value is always a fresh copy, so handing it to the write payload
            // cannot alias the source member's live row.
            var addressable = sprite.Value;
            if (addressable is null)
            {
                // No addressable value yet. Either the wrapper was detached
                // from a Unity sprite the asset database does not track — in
                // which case ValueForSprite raises the diagnostic callers
                // already know — or the source member simply has no row, which
                // writes null exactly as it did before P42.
                var resolved = sprite.Resolve();
                return resolved is null
                    ? null
                    : NeoAssetResolver.ValueForSprite(
                        client.assetDatabase,
                        resolved,
                        expectedTemplateId,
                        memberName);
            }

            ValidateSpriteTemplate(
                client,
                addressable.fileId,
                expectedTemplateId,
                memberName);
            return addressable;
        }

        /// <summary>
        /// Template check for a sprite write that already carries an
        /// addressable value and therefore has no resolved
        /// <see cref="UnityEngine.Sprite"/> to reverse-resolve. Mirrors the
        /// validation inside <c>NeoAssetResolver.ValueForSprite</c> — same
        /// message, same wording — so both sprite write paths report a
        /// wrong-sheet sprite identically.
        /// </summary>
        private static void ValidateSpriteTemplate(
            NeoClient client,
            string fileId,
            string? expectedTemplateId,
            string? memberName)
        {
            // No template on the member means there is nothing to validate,
            // matching NeoAssetResolver.ValidateTemplate's first guard.
            if (expectedTemplateId is null)
                return;

            var subject = memberName ?? "Sprite member";
            var database = client.assetDatabase ?? NeoAssetDatabase.LoadDefault();
            var entry = database?.TryGetEntry(fileId);
            if (entry is null)
            {
                // The member demands a template and the file is not in this
                // Unity project's asset database, so the check cannot run.
                // Fail loudly rather than let an unvalidated sprite reach the
                // row: an unknown file is indistinguishable from a sprite off
                // the wrong sheet, which is precisely what this guard exists
                // to catch.
                throw new InvalidOperationException(
                    $"Sprite file '{fileId}' is not in this Unity project's asset database, so it cannot be " +
                    $"validated against the Unity template required by '{subject}'. " +
                    $"Expected template id '{expectedTemplateId}'. Run `neo pull` and `neo export`, then try again.");
            }

            if (entry.TemplateId == expectedTemplateId)
                return;

            var actualTemplate = entry.TemplateId ?? "<none>";
            var fileName = string.IsNullOrWhiteSpace(entry.FileName)
                ? entry.FileId
                : entry.FileName;
            throw new InvalidOperationException(
                $"Sprite '{fileName}' does not match the Unity template required by '{subject}'. " +
                $"Expected template id '{expectedTemplateId}', actual template id '{actualTemplate}'.");
        }

        public static FileValue? AudioValue(
            NeoClient client,
            AudioClip? audioClip,
            string? expectedTemplateId = null,
            string? memberName = null)
        {
            return audioClip is null
                ? null
                : NeoAssetResolver.ValueForAudioClip(
                    client.assetDatabase,
                    audioClip,
                    expectedTemplateId,
                    memberName);
        }

        public static NeoVector2Value Vector2Value(Vector2 value)
        {
            return NeoVectorValues.FromVector2(value);
        }

        public static NeoVector2Value Vector2IntValue(Vector2Int value)
        {
            return NeoVectorValues.FromVector2Int(value);
        }

        public static NeoVector3Value Vector3Value(Vector3 value)
        {
            return NeoVectorValues.FromVector3(value);
        }

        public static NeoVector3Value Vector3IntValue(Vector3Int value)
        {
            return NeoVectorValues.FromVector3Int(value);
        }

        public static NeoColorValue ColorValue(Color value)
        {
            return NeoColorValues.FromColor(value);
        }

        public static Color? ReadColorValue(object? value)
        {
            if (value is null)
                return null;
            if (value is Color color)
                return color;
            if (value is NeoReadOnlyColor wrapper)
                return wrapper.Value;
            if (value is NeoColorValue raw)
                return NeoColorValues.ToColor(raw);
            if (TryReadColorComponents(value, out float r, out float g, out float b, out float a))
            {
                return new Color(r, g, b, a);
            }
            return null;
        }

        public static Vector2? ReadVector2Value(object? value)
        {
            if (value is null)
                return null;
            if (value is Vector2 vector)
                return vector;
            if (value is NeoReadOnlyVector2 wrapper)
                return wrapper.Value;
            if (value is NeoVector2Value raw)
                return NeoVectorValues.ToVector2(raw);
            if (TryReadVectorComponents(value, false, out double x, out double y, out _))
            {
                return new Vector2((float)x, (float)y);
            }
            return null;
        }

        public static Vector2Int? ReadVector2IntValue(object? value)
        {
            if (value is null)
                return null;
            if (value is Vector2Int vector)
                return vector;
            if (value is NeoReadOnlyVector2Int wrapper)
                return wrapper.Value;
            if (value is NeoVector2Value raw)
                return NeoVectorValues.ToVector2Int(raw);
            if (TryReadVectorComponents(value, false, out double x, out double y, out _))
            {
                return NeoVectorValues.ToVector2Int(new NeoVector2Value { x = x, y = y });
            }
            return null;
        }

        public static Vector3? ReadVector3Value(object? value)
        {
            if (value is null)
                return null;
            if (value is Vector3 vector)
                return vector;
            if (value is NeoReadOnlyVector3 wrapper)
                return wrapper.Value;
            if (value is NeoVector3Value raw)
                return NeoVectorValues.ToVector3(raw);
            if (TryReadVectorComponents(value, true, out double x, out double y, out double z))
            {
                return new Vector3((float)x, (float)y, (float)z);
            }
            return null;
        }

        public static Vector3Int? ReadVector3IntValue(object? value)
        {
            if (value is null)
                return null;
            if (value is Vector3Int vector)
                return vector;
            if (value is NeoReadOnlyVector3Int wrapper)
                return wrapper.Value;
            if (value is NeoVector3Value raw)
                return NeoVectorValues.ToVector3Int(raw);
            if (TryReadVectorComponents(value, true, out double x, out double y, out double z))
            {
                return NeoVectorValues.ToVector3Int(new NeoVector3Value { x = x, y = y, z = z });
            }
            return null;
        }

        public static void SetVector2(
            NeoMemberClassWritable node,
            string key,
            Vector2 value)
        {
            SetValue(node, key, Value(Vector2Value(value)));
        }

        public static void SetVector2Int(
            NeoMemberClassWritable node,
            string key,
            Vector2Int value)
        {
            SetValue(node, key, Value(Vector2IntValue(value)));
        }

        public static void SetVector3(
            NeoMemberClassWritable node,
            string key,
            Vector3 value)
        {
            SetValue(node, key, Value(Vector3Value(value)));
        }

        public static void SetVector3Int(
            NeoMemberClassWritable node,
            string key,
            Vector3Int value)
        {
            SetValue(node, key, Value(Vector3IntValue(value)));
        }

        // ------------------------------------------------------------------
        // Wrapper-typed write funnels (specs/color-member.md §4/§6.2, as
        // amended by P42 decision D6).
        //
        // Generated property setters route through these: `obj.Position = v`
        // reads the supplied wrapper's *current* value once and writes that
        // value. Assignment is therefore still a value copy — assigning
        // `a.Position = b.Position` does not link the two members, and later
        // edits to `b` do not reach `a`.
        //
        // What changed in P42 is the wrapper itself, so the old unqualified
        // "value-copy semantics, never a live link" is now only half true and
        // has to be read per binding:
        //
        //   * A DETACHED wrapper — one built from a plain value: the implicit
        //     operator, `new NeoVector3(...)`, a factory argument — owns its
        //     value. Mutating a component is local and reaches the project
        //     only when the wrapper is assigned through one of these funnels.
        //     This is the case the old comment described.
        //
        //   * A BOUND wrapper — one minted from a member node, which is what
        //     every generated getter now returns — IS a live link to its own
        //     leaf. `obj.Position.y = 1f` writes through immediately, without
        //     passing through here at all (P42 §1.2 read-modify-write, guarded
        //     by NeoStructuredLeafWriteGuard per decision D5). These funnels
        //     are only the whole-value assignment path.
        //
        // The native-typed overloads above stay for NeoScript marshalling and
        // value-row creation. The null guard throws a distinct
        // ArgumentNullException because an implicit-conversion NRE would
        // otherwise surface with a useless message. The plain and placement
        // funnels for one wrapper type share that guard, so the two families
        // cannot drift apart on what they throw.
        // ------------------------------------------------------------------

        private static Vector2Int RequiredValue(NeoReadOnlyVector2Int value, string key) =>
            value is null
                ? throw new ArgumentNullException(
                    nameof(value),
                    $"Cannot assign a null Vector2Int wrapper to required member '{key}'.")
                : value.Value;

        private static Vector3 RequiredValue(NeoReadOnlyVector3 value, string key) =>
            value is null
                ? throw new ArgumentNullException(
                    nameof(value),
                    $"Cannot assign a null Vector3 wrapper to required member '{key}'.")
                : value.Value;

        public static void SetVector2(
            NeoMemberClassWritable node,
            string key,
            NeoReadOnlyVector2 value)
        {
            if (value is null)
            {
                throw new ArgumentNullException(
                    nameof(value),
                    $"Cannot assign a null Vector2 wrapper to required member '{key}'.");
            }
            SetVector2(node, key, value.Value);
        }

        public static void SetVector2OrClear(
            NeoMemberClassWritable node,
            string key,
            NeoReadOnlyVector2? value)
        {
            if (value is null)
            {
                node.Unset(key);
                return;
            }
            SetVector2(node, key, value.Value);
        }

        public static void SetVector2Int(
            NeoMemberClassWritable node,
            string key,
            NeoReadOnlyVector2Int value)
        {
            SetVector2Int(node, key, RequiredValue(value, key));
        }

        public static void SetVector2IntOrClear(
            NeoMemberClassWritable node,
            string key,
            NeoReadOnlyVector2Int? value)
        {
            if (value is null)
            {
                node.Unset(key);
                return;
            }
            SetVector2Int(node, key, value.Value);
        }

        public static void SetVector3(
            NeoMemberClassWritable node,
            string key,
            NeoReadOnlyVector3 value)
        {
            SetVector3(node, key, RequiredValue(value, key));
        }

        public static void SetVector3OrClear(
            NeoMemberClassWritable node,
            string key,
            NeoReadOnlyVector3? value)
        {
            if (value is null)
            {
                node.Unset(key);
                return;
            }
            SetVector3(node, key, value.Value);
        }

        // ------------------------------------------------------------------
        // Placement write funnels. Generated setters for an object's Position
        // and a tile's Cell call these, so the write reaches the client's
        // placement API and the grid indexes learn about the move. The plain
        // funnels above store a scalar without consulting the grid.

        public static void SetPlacementVector3(
            NeoMemberClassWritable node,
            string key,
            NeoReadOnlyVector3 value)
        {
            node.SetPlacementValue(key, Value(Vector3Value(RequiredValue(value, key))));
        }

        public static void SetPlacementVector3OrClear(
            NeoMemberClassWritable node,
            string key,
            NeoReadOnlyVector3? value)
        {
            if (value is null)
            {
                node.Unset(key);
                return;
            }
            SetPlacementVector3(node, key, value);
        }

        public static void SetPlacementVector2Int(
            NeoMemberClassWritable node,
            string key,
            NeoReadOnlyVector2Int value)
        {
            node.SetPlacementValue(key, Value(Vector2IntValue(RequiredValue(value, key))));
        }

        public static void SetPlacementVector2IntOrClear(
            NeoMemberClassWritable node,
            string key,
            NeoReadOnlyVector2Int? value)
        {
            if (value is null)
            {
                node.Unset(key);
                return;
            }
            SetPlacementVector2Int(node, key, value);
        }

        public static void SetVector3Int(
            NeoMemberClassWritable node,
            string key,
            NeoReadOnlyVector3Int value)
        {
            if (value is null)
            {
                throw new ArgumentNullException(
                    nameof(value),
                    $"Cannot assign a null Vector3Int wrapper to required member '{key}'.");
            }
            SetVector3Int(node, key, value.Value);
        }

        public static void SetVector3IntOrClear(
            NeoMemberClassWritable node,
            string key,
            NeoReadOnlyVector3Int? value)
        {
            if (value is null)
            {
                node.Unset(key);
                return;
            }
            SetVector3Int(node, key, value.Value);
        }

        public static void SetColor(
            NeoMemberClassWritable node,
            string key,
            NeoReadOnlyColor value)
        {
            if (value is null)
            {
                throw new ArgumentNullException(
                    nameof(value),
                    $"Cannot assign a null Color wrapper to required member '{key}'.");
            }
            SetValue(node, key, Value(ColorValue(value.Value)));
        }

        public static void SetColorOrClear(
            NeoMemberClassWritable node,
            string key,
            NeoReadOnlyColor? value)
        {
            if (value is null)
            {
                node.Unset(key);
                return;
            }
            SetValue(node, key, Value(ColorValue(value.Value)));
        }

        public static TGenerated GetOrCreateGeneratedClassValue<TGenerated>(
            NeoClient client,
            NeoMemberClass node,
            Func<TGenerated> create)
            where TGenerated : NeoGeneratedClassValue
        {
            return client.GetOrCreateGeneratedClassValue(node, create);
        }

        public static TGenerated GetOrCreateGeneratedClassValue<TGenerated>(
            NeoClient client,
            NeoMemberClass node,
            Func<NeoClient, NeoMemberClass, TGenerated> create)
            where TGenerated : NeoGeneratedClassValue
        {
            return client.GetOrCreateGeneratedClassValue(node, create);
        }

        private sealed class ClassFactory
        {
            internal readonly Type Type;
            internal readonly ReadOnlyClassFactory Create;
            internal readonly WritableClassFactory? Writable;

            internal ClassFactory(Type type, ReadOnlyClassFactory create, WritableClassFactory? writable)
            {
                Type = type;
                Create = create;
                Writable = writable;
            }
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, ClassFactory> registeredClasses = new();
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Type Definition, TypeBinding Key, TypeBinding? Second), ClassFactory> constructions = new();

        /// <summary>
        /// Registers the factories of a closed class. For concrete generic rows the
        /// first two arguments are positional. For higher arity pass the full binding as key.
        /// The generic definition scopes the key to its generated assembly.
        /// </summary>
        public static void RegisterClass<T>(ReadOnlyClassFactory create, WritableClassFactory? writable = null, TypeBinding? key = null, TypeBinding? secondKey = null)
            where T : NeoGeneratedClassValue
        {
            if (secondKey is not null && key is null)
                throw new ArgumentException("A second argument requires the first.", nameof(secondKey));
            if (key is not null && !typeof(T).IsConstructedGenericType)
                throw new ArgumentException("A construction key requires a closed generic class.", nameof(key));
            var factory = new ClassFactory(typeof(T), create, writable);
            registeredClasses[typeof(T)] = factory;
            if (key is not null)
                constructions[(typeof(T).GetGenericTypeDefinition(), Erased(key), secondKey is null ? null : Erased(secondKey))] = factory;
        }

        internal static (ReadOnlyClassFactory? Create, WritableClassFactory? CreateWritable) RegisteredClassFactories(Type type) =>
            FactoryFor(type) is { } factory ? (factory.Create, factory.Writable) : default;

        /// <summary>
        /// A row whose class is generic, as its closed construction: what a
        /// generated factory for another type, such as an abstract base, builds
        /// for it. The construction comes from the row's own bindings. Null
        /// when the row's class isn't generic, when <paramref name="requested"/>
        /// already constructs it, when the construction isn't a
        /// <paramref name="requested"/>, or when a type argument has no single
        /// C# spelling.
        /// </summary>
        internal static NeoGeneratedClassValue? CreateGenericClassValue(NeoClient client, NeoMemberClass node, Type requested)
        {
            if (node.SchemaClass.genericParams is not { Count: > 0 } parameters)
                return null;
            string classId = node.ClassId;
            if (!client.TypeArguments.TryGetClassType(classId, out Type definition) || !definition.IsGenericTypeDefinition)
                return null;
            if (requested.IsGenericType && requested.GetGenericTypeDefinition() == definition)
                return null;
            IReadOnlyDictionary<string, NeoGenericEnvEntry> env = node.GenericEnv;
            // In declaration order the first two arguments fit in the key
            // without building a dictionary or a composite TypeBinding.
            TypeBinding key;
            TypeBinding? second = null;
            if (parameters.Count is 1 or 2)
            {
                if (!env.TryGetValue(parameters[0].id, out var entry) || !entry.IsBound)
                    return null;
                key = Erased(NeoTypeBindings.ArgumentOfEntry(client, entry, env));
                if (parameters.Count == 2)
                {
                    if (!env.TryGetValue(parameters[1].id, out entry) || !entry.IsBound)
                        return null;
                    second = Erased(NeoTypeBindings.ArgumentOfEntry(client, entry, env));
                }
            }
            else
            {
                var bindings = new Dictionary<string, TypeBinding>(parameters.Count, StringComparer.Ordinal);
                foreach (GenericParamDeclaration parameter in parameters)
                {
                    if (!env.TryGetValue(parameter.id, out var entry) || !entry.IsBound)
                        return null;
                    bindings[parameter.id] = Erased(NeoTypeBindings.ArgumentOfEntry(client, entry, env));
                }
                key = TypeBinding.Closed(new TypeHead(MemberKind.Class, true, classId: classId), bindings);
            }
            if (!constructions.TryGetValue((definition, key, second), out var factory))
                factory = BindConstruction(client, definition, parameters, key, second);
            if (!requested.IsAssignableFrom(factory.Type))
                return null;
            if (node is NeoMemberClassWritable writable && factory.Writable is not null)
                return (NeoGeneratedClassValue)factory.Writable(client, writable);
            return (NeoGeneratedClassValue)factory.Create(client, node);
        }

        /// <summary>
        /// P67 §7.1 — resolves one declared variant of <typeparamref name="T"/>.
        /// Generated `Class.Variants` entries call this helper.
        /// </summary>
        [System.ComponentModel.EditorBrowsable(
            System.ComponentModel.EditorBrowsableState.Never)]
        public static NeoVariant<T> ResolveVariant<T>(
            NeoClient client,
            string variantId)
            where T : NeoGeneratedClassValue
        {
            if (client is null)
                throw new ArgumentNullException(nameof(client));
            if (string.IsNullOrWhiteSpace(variantId))
            {
                throw new ArgumentException(
                    "A variant id is required.",
                    nameof(variantId));
            }
            return client.GetOrCreateVariant<T>(variantId);
        }

        /// <summary>P68 §7 — resolves one collection-bound variant handle.</summary>
        [System.ComponentModel.EditorBrowsable(
            System.ComponentModel.EditorBrowsableState.Never)]
        public static NeoLookupVariant<T, TValue> ResolveLookupVariant<T, TValue>(
            NeoClient client,
            string variantId)
            where T : NeoGeneratedClassValue
            where TValue : NeoGeneratedClassValue
        {
            if (client is null)
                throw new ArgumentNullException(nameof(client));
            if (string.IsNullOrWhiteSpace(variantId))
            {
                throw new ArgumentException(
                    "A lookup variant id is required.",
                    nameof(variantId));
            }
            return client.GetOrCreateLookupVariant<T, TValue>(variantId);
        }

        /// <summary>
        /// P67 §3.4 — resolves the reserved `Base` entry: the class itself with
        /// no variant applied, whose `Initialize` is the class's own
        /// construction. Generated `Class.Variants.Base` calls this helper.
        /// </summary>
        [System.ComponentModel.EditorBrowsable(
            System.ComponentModel.EditorBrowsableState.Never)]
        public static NeoVariant<T> ResolveBaseVariant<T>(
            NeoClient client,
            string classId)
            where T : NeoGeneratedClassValue
        {
            if (client is null)
                throw new ArgumentNullException(nameof(client));
            if (string.IsNullOrWhiteSpace(classId))
            {
                throw new ArgumentException(
                    "A class id is required.",
                    nameof(classId));
            }
            return client.GetOrCreateBaseVariant<T>(classId);
        }

        /// <summary>
        /// P67 §7.4 — reads a `Variant` member's stored `{classId, variantId}`
        /// pair into a resolved handle.
        ///
        /// <para>A null <c>variantId</c> resolves to the base entry of the
        /// *stored* class, which may be a subclass of the member's declared
        /// target: §6 covariance is a property of the value, so the read has to
        /// honour it rather than re-deriving the class from `T`.</para>
        ///
        /// <para>Returns null only when the member holds no selection at all,
        /// which a nullable declaration is the only way to reach.</para>
        /// </summary>
        [System.ComponentModel.EditorBrowsable(
            System.ComponentModel.EditorBrowsableState.Never)]
        public static NeoVariant<T>? ResolveVariantValue<T>(NeoMemberVariant node)
            where T : NeoGeneratedClassValue
        {
            if (node is null)
                throw new ArgumentNullException(nameof(node));
            VariantRefValue? selection = node.value?.value;
            if (selection is null)
            {
                if (node.member.Requirement != NeoMemberRequirementKind.Required)
                    return null;
                throw new InvalidOperationException(
                    $"Required variant member '{node.member.name}' has no selection.");
            }
            return ResolveVariantSelection<T>(
                node.Client,
                selection.classId,
                selection.variantId,
                selection.rowValueId,
                $"Variant member '{node.member.name}'");
        }

        /// <summary>The handle for one stored variant pair; <paramref name="holder"/> names it in errors.</summary>
        private static NeoVariant<T> ResolveVariantSelection<T>(
            NeoClient client,
            string classId,
            string? variantId,
            string? rowValueId,
            string holder)
            where T : NeoGeneratedClassValue
        {
            if (variantId is null)
            {
                if (rowValueId is not null)
                {
                    throw new InvalidOperationException(
                        $"{holder} binds row '{rowValueId}' to Base.");
                }
                return client.GetOrCreateBaseVariant<T>(classId);
            }
            if (rowValueId is not null)
            {
                if (!client.TryGetVariant(
                        variantId,
                        out VariantRecord? record))
                {
                    throw new InvalidOperationException(
                        $"Variant '{variantId}' is not in this project export.");
                }
                NeoGeneratedClassValue? row =
                    client.ResolveRegisteredGeneratedClassValue(rowValueId);
                if (row is null)
                {
                    throw new InvalidOperationException(
                        $"{holder} binds missing or unregistered row '{rowValueId}'. Regenerate the project's C# types.");
                }
                NeoVariantSupport.ValidateLookupRow(client, record!, row);
                return new NeoVariant<T>(client, classId, record, row);
            }
            return client.GetOrCreateVariant<T>(variantId);
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Func<NeoClient, string, string?, string?, string, object>> variantSelectionReaders = new();

        /// <summary>Registers the target of a generated variant reference.</summary>
        public static void RegisterVariant<T>() where T : NeoGeneratedClassValue =>
            variantSelectionReaders[typeof(NeoVariant<T>)] = ResolveVariantSelection<T>;

        /// <summary>P112 §8. A script variant value as the <see cref="NeoVariant{T}"/> <paramref name="type"/> names.</summary>
        private static object VariantHandle(NeoClient client, Type type, NeoVariantReference variant)
        {
            if (!variantSelectionReaders.TryGetValue(type, out var read))
            {
                CloseRegistration(RegisterVariant<NeoGeneratedClassValue>, type.GetGenericArguments());
                read = variantSelectionReaders[type];
            }
            return read(client, variant.classId, variant.variantId, variant.rowValueId, "A reference");
        }

        /// <summary>P68 §6 — resolves an unbound lookup-variant member.</summary>
        [System.ComponentModel.EditorBrowsable(
            System.ComponentModel.EditorBrowsableState.Never)]
        public static NeoLookupVariant<T, TValue>? ResolveLookupVariantValue<T, TValue>(
            NeoMemberVariant node)
            where T : NeoGeneratedClassValue
            where TValue : NeoGeneratedClassValue
        {
            if (node is null)
                throw new ArgumentNullException(nameof(node));
            VariantRefValue? selection = node.value?.value;
            if (selection is null)
            {
                if (node.member.Requirement != NeoMemberRequirementKind.Required)
                    return null;
                throw new InvalidOperationException(
                    $"Required lookup variant member '{node.member.name}' has no selection.");
            }
            if (selection.variantId is null)
            {
                throw new InvalidOperationException(
                    $"Lookup variant member '{node.member.name}' cannot select Base.");
            }
            if (selection.rowValueId is not null)
            {
                throw new InvalidOperationException(
                    $"Lookup variant member '{node.member.name}' must stay unbound; row '{selection.rowValueId}' belongs on a plain Variant member.");
            }
            return node.Client.GetOrCreateLookupVariant<T, TValue>(selection.variantId);
        }

        /// <summary>
        /// P67 §7.4 — the write half. A variant member is written by identity:
        /// the handle already knows which class and which record it names, and
        /// nothing about the variant's own graph is copied into the member.
        ///
        /// <para>Known limitation: a handle minted by a DIFFERENT client is
        /// accepted without validation. What crosses is a pair of ids, not a
        /// live object, so the write is well defined; it is only meaningful if
        /// the destination project happens to carry the same ids. Validating
        /// here is not possible — the destination is the node
        /// <see cref="SetValue"/> receives, which this marshaller never sees —
        /// and commit-time validation is the authority on dangling variant ids
        /// (P67 §6), so a bad pair is caught on the next push rather than
        /// silently resolving to the wrong variant at runtime: a missing record
        /// throws on resolution.</para>
        /// </summary>
        [System.ComponentModel.EditorBrowsable(
            System.ComponentModel.EditorBrowsableState.Never)]
        public static NeoValueWritePayload? VariantValue<T>(NeoVariant<T>? variant)
            where T : NeoGeneratedClassValue
        {
            if (variant is null)
                return Value<VariantRefValue>(null);
            return Value(new VariantRefValue
            {
                classId = variant.ClassId,
                variantId = variant.VariantId,
                rowValueId = variant.RowValueId,
            });
        }

        /// <summary>P68 §6 — writes an unbound lookup-variant handle.</summary>
        [System.ComponentModel.EditorBrowsable(
            System.ComponentModel.EditorBrowsableState.Never)]
        public static NeoValueWritePayload? VariantValue<T, TValue>(
            NeoLookupVariant<T, TValue>? variant)
            where T : NeoGeneratedClassValue
            where TValue : NeoGeneratedClassValue
        {
            if (variant is null)
                return Value<VariantRefValue>(null);
            return Value(new VariantRefValue
            {
                classId = variant.ClassId,
                variantId = variant.VariantId,
                rowValueId = null,
            });
        }

        /// <summary>
        /// P67 §4.2 — the seam generated `ToVariant` methods call. Application
        /// is always in place; the value is <paramref name="source"/>.
        /// </summary>
        [System.ComponentModel.EditorBrowsable(
            System.ComponentModel.EditorBrowsableState.Never)]
        public static T ApplyVariant<T>(T source, NeoVariant<T> variant)
            where T : NeoGeneratedClassValue
        {
            if (source is null)
                throw new ArgumentNullException(nameof(source));
            if (variant is null)
                throw new ArgumentNullException(nameof(variant));
            return variant.Apply(source);
        }

        /// <summary>P68 §4.2 — applies a lookup variant in place.</summary>
        [System.ComponentModel.EditorBrowsable(
            System.ComponentModel.EditorBrowsableState.Never)]
        public static T ApplyLookupVariant<T, TValue>(
            T source,
            NeoLookupVariant<T, TValue> variant,
            TValue value)
            where T : NeoGeneratedClassValue
            where TValue : NeoGeneratedClassValue
        {
            if (source is null)
                throw new ArgumentNullException(nameof(source));
            if (variant is null)
                throw new ArgumentNullException(nameof(variant));
            if (value is null)
                throw new ArgumentNullException(nameof(value));
            return variant.Apply(source, value);
        }

        /// <summary>
        /// Resolves and caches an authored animation clip for a generated
        /// target value. Generated clip properties call this helper.
        /// </summary>
        public static NeoAnimationClip<T> GetAnimationClip<T>(
            T target,
            string schemaKey)
            where T : NeoGeneratedClassValue
        {
            if (target is null)
                throw new ArgumentNullException(nameof(target));
            return target.Client.GetOrCreateAnimationClip(target, schemaKey);
        }

        /// <summary>
        /// Core of the generated <c>GetChild&lt;T&gt;</c> family. Enumerates a generated
        /// Children collection live (no caching), returning the first child assignable
        /// to <typeparamref name="TChild"/> in list order, optionally filtered by an
        /// ordinal match on the child's <c>Name</c>. Each match is resolved to its
        /// writable twin when one exists, otherwise returned as-is.
        /// </summary>
        public static bool TryGetGeneratedChild<TChild>(
            System.Collections.IEnumerable? children,
            string? name,
            out TChild child)
            where TChild : NeoGeneratedClassValue
        {
            if (children is not null)
            {
                foreach (var item in children)
                {
                    var resolved = ResolveGeneratedChild<TChild>(item, name);
                    if (resolved is null)
                        continue;
                    child = resolved;
                    return true;
                }
            }

            child = null!;
            return false;
        }

        /// <summary>
        /// Required variant of <see cref="TryGetGeneratedChild{TChild}"/> for children
        /// the content contract guarantees to exist.
        /// </summary>
        public static TChild GetRequiredGeneratedChild<TChild>(
            NeoGeneratedClassValue owner,
            System.Collections.IEnumerable? children,
            string? name)
            where TChild : NeoGeneratedClassValue
        {
            if (owner is null)
                throw new ArgumentNullException(nameof(owner));
            if (TryGetGeneratedChild(children, name, out TChild child))
            {
                return child;
            }

            string nameFilter = name is null ? string.Empty : $" named '{name}'";
            throw new InvalidOperationException(
                $"Generated value '{NeoDiagnostic.NameOf(owner)}' (valueId '{owner.valueId}') has no child of type '{NeoDiagnostic.NameOf(typeof(TChild))}'{nameFilter}.");
        }

        /// <summary>
        /// Plural variant of <see cref="TryGetGeneratedChild{TChild}"/>: every child
        /// assignable to <typeparamref name="TChild"/>, in list order.
        /// </summary>
        public static IReadOnlyList<TChild> GetGeneratedChildren<TChild>(
            System.Collections.IEnumerable? children)
            where TChild : NeoGeneratedClassValue
        {
            if (children is null)
                return Array.Empty<TChild>();

            var matches = new List<TChild>();
            foreach (var item in children)
            {
                var resolved = ResolveGeneratedChild<TChild>(item, name: null);
                if (resolved is null)
                    continue;
                matches.Add(resolved);
            }
            return matches;
        }

        private static TChild? ResolveGeneratedChild<TChild>(object? item, string? name)
            where TChild : NeoGeneratedClassValue
        {
            if (item is not NeoGeneratedClassValue value)
                return null;

            TChild? typed;
            if (value.TryWritable(out TChild writable))
            {
                typed = writable;
            }
            else
            {
                typed = value as TChild;
            }
            if (typed is null)
                return null;

            if (name is not null
                && !string.Equals((typed as INeoNamedValue)?.NeoName, name, StringComparison.Ordinal))
            {
                return null;
            }

            return typed;
        }

        public static object? ResolveClassValue(
            NeoClient client,
            string valueId,
            IReadOnlyDictionary<string, ReadOnlyClassFactory> readOnlyFactories,
            IReadOnlyDictionary<string, WritableClassFactory> savedFactories)
            => ResolveClassValue(client, valueId, readOnlyFactories, savedFactories, null);

        internal static object? ResolveClassValue(
            NeoClient client,
            string valueId,
            IReadOnlyDictionary<string, ReadOnlyClassFactory> readOnlyFactories,
            IReadOnlyDictionary<string, WritableClassFactory> savedFactories,
            NeoValueOwnership? placementOwnership,
            InterfaceResolver? interfaceResolver = null)
        {
            ClassMember? member = null;
            NeoValueNode? node = null;
            return ResolveClassValue(client, valueId, readOnlyFactories, savedFactories, placementOwnership, ref member, ref node, interfaceResolver);
        }

        /// <param name="member">
        /// The value's inferred member: filled here when null, reused
        /// otherwise by a caller that knows the value's parent edges are unchanged.
        /// </param>
        /// <param name="node">The value's node, kept by the caller so a repeat read skips the id lookup.</param>
        /// <param name="interfaceResolver">
        /// P113 §6. Builds a row whose class has no factory, an open generic
        /// class, as the interface the caller converts to.
        /// </param>
        internal static object? ResolveClassValue(
            NeoClient client,
            string valueId,
            IReadOnlyDictionary<string, ReadOnlyClassFactory> readOnlyFactories,
            IReadOnlyDictionary<string, WritableClassFactory> savedFactories,
            NeoValueOwnership? placementOwnership,
            ref ClassMember? member,
            ref NeoValueNode? node,
            InterfaceResolver? interfaceResolver = null)
        {
            if (placementOwnership == NeoValueOwnership.Save && member is null && client.CanReadPrivatePlacement
                && client.saveValues.TryGetValue(valueId, out var stored) && stored is ObjectMemberValue { inlineFields.layout: not null } placed
                && client.OpenStoredView(placed, null) is { } projected)
                return projected;
            NeoValueOwnership ownership = placementOwnership
                ?? (client.TryGetValueOwnership(valueId, ref node, out NeoValueOwnership existing)
                    ? existing : NeoValueOwnership.Asset);
            if (client.ReadValue(ownership, valueId, ref node) is not ObjectMemberValue value)
            {
                return null;
            }
            string? classId = ResolveClassValueClassId(client, valueId, value);
            if (string.IsNullOrEmpty(classId))
                return null;

            // Grid queries return objects by row id, including those stored
            // inline. Native calls must find the handler on that same view.
            bool byId = member is null && (!string.IsNullOrEmpty(value.containerId)
                || client.HasWorldKind(classId, "object"));
            if (member is null && !byId && client.TryInferMemberForValueId(valueId, out Member? inferred, ownership))
                member = inferred as ClassMember;

            // Generated factories memoize by declaration, placement and storage.
            // Check before constructing a node: registering a replacement would
            // strand the cached view outside subsequent replay refreshes.
            var key = new NeoNodeKey(member?.RuntimeDeclarationIdentity ?? UnplacedClassMemberId(classId!), valueId, ownership);
            if (client.TryGetGeneratedClassValue(key, out var cached)
                && cached.classId == classId)
                return cached;
            member ??= byId
                ? ClassValueMember(client, valueId, value, classId!)
                : UnplacedClassMember(client, classId!, null, value);

            bool saved = ownership is NeoValueOwnership.Save or NeoValueOwnership.Session or NeoValueOwnership.User;
            if (saved && savedFactories.TryGetValue(classId, out var savedFactory))
            {
                return savedFactory(
                    client,
                    new NeoMemberClassWritable(client, member, valueId, ownership, bindsOnRead: true));
            }

            if (readOnlyFactories.TryGetValue(classId, out var readOnlyFactory))
            {
                return readOnlyFactory(client, new NeoMemberClass(client, member, valueId, ownership, bindsOnRead: true));
            }

            NeoMemberClass classNode = saved
                ? new NeoMemberClassWritable(client, member, valueId, ownership, bindsOnRead: true)
                : new NeoMemberClass(client, member, valueId, ownership, bindsOnRead: true);
            string parent = classNode.GeneratedClassId;
            if (parent != classId)
            {
                if (classNode is NeoMemberClassWritable writable && savedFactories.TryGetValue(parent, out var write))
                    return write(client, writable);
                if (readOnlyFactories.TryGetValue(parent, out var read))
                    return read(client, classNode);
            }
            // A generic class has no factory of its own here: build its
            // construction, unless the caller converts to an interface.
            return interfaceResolver is null
                ? CreateGenericClassValue(client, classNode, typeof(NeoGeneratedClassValue))
                : interfaceResolver(client, classNode, readOnly: false);
        }

        /// <summary>
        /// P113 §6. Builds a generic interface's open implementers from a row:
        /// codegen emits one per generic interface and registers it in
        /// <see cref="NeoInterfaceResolvers{I}"/> for each construction the
        /// project names.
        /// </summary>
        public delegate object? InterfaceResolver(NeoClient client, NeoMemberClass node, bool readOnly);

        /// <summary>
        /// P113 §6. The one conversion of a Neo row to an interface type. It
        /// returns the row's cached generated value, then what the resolver
        /// registered for <typeparamref name="I"/> builds, then the value the
        /// row's class factory builds.
        /// </summary>
        public static I? ResolveInterfaceValue<I>(NeoClient client, NeoMemberClass? node, bool readOnly)
            where I : class =>
            node is { HasInstance: true } ? (I)ResolveInterfaceObject<I>(client, node, readOnly) : null;

        /// <summary>
        /// <see cref="ResolveInterfaceValue{I}"/> for a codec whose
        /// <typeparamref name="T"/> is unconstrained. The result is a
        /// <typeparamref name="T"/>.
        /// </summary>
        internal static object ResolveInterfaceObject<T>(NeoClient client, NeoMemberClass node, bool readOnly)
        {
            if (client.TryGetGeneratedClassValue(node.RegistryKey, out var cached)
                && cached.classId == node.ClassId)
            {
                return AsInterface<T>(cached, node);
            }
            if (NeoInterfaceResolvers<T>.Resolver?.Invoke(client, node, readOnly) is { } resolved)
                return AsInterface<T>(resolved, node);
            if (client.CreateRegisteredGeneratedClassValue(node, readOnly) is { } created)
                return AsInterface<T>(created, node);
            throw new NeoTypeArgumentException(
                $"A {node.SchemaClassName} row can't be read as {CSharpTypeName(typeof(T))}, because the project never names that construction.");
        }

        private static object AsInterface<T>(object value, NeoMemberClass node) =>
            value is T
                ? value
                : throw new InvalidCastException(
                    $"A {node.SchemaClassName} row isn't a {CSharpTypeName(typeof(T))}.");

        private static readonly Dictionary<Type, string> CSharpKeywords = new()
        {
            [typeof(object)] = "object",
            [typeof(bool)] = "bool",
            [typeof(byte)] = "byte",
            [typeof(sbyte)] = "sbyte",
            [typeof(char)] = "char",
            [typeof(short)] = "short",
            [typeof(ushort)] = "ushort",
            [typeof(int)] = "int",
            [typeof(uint)] = "uint",
            [typeof(long)] = "long",
            [typeof(ulong)] = "ulong",
            [typeof(float)] = "float",
            [typeof(double)] = "double",
            [typeof(decimal)] = "decimal",
            [typeof(string)] = "string",
            [typeof(void)] = "void",
        };

        /// <summary>
        /// <paramref name="type"/> as C# spells it, such as
        /// <c>IKeyed&lt;string, Seed&gt;</c>, <c>int?</c>, <c>long[]</c> or
        /// <c>(int, string)</c>.
        /// </summary>
        internal static string CSharpTypeName(Type type)
        {
            if (CSharpKeywords.TryGetValue(type, out string? keyword))
                return keyword;
            if (type.IsArray)
                return CSharpTypeName(type.GetElementType()!) + "[" + new string(',', type.GetArrayRank() - 1) + "]";
            if (Nullable.GetUnderlyingType(type) is Type underlying)
                return CSharpTypeName(underlying) + "?";
            if (!type.IsGenericType)
                return NeoDiagnostic.NameOf(type);
            Type[] arguments = type.GetGenericArguments();
            var names = new string[arguments.Length];
            for (int i = 0; i < arguments.Length; i++)
                names[i] = CSharpTypeName(arguments[i]);
            if (arguments.Length > 1 && !type.IsGenericTypeDefinition && type.IsValueType && typeof(System.Runtime.CompilerServices.ITuple).IsAssignableFrom(type))
                return "(" + string.Join(", ", names) + ")";
            string typeName = NeoDiagnostic.NameOf(type);
            string name = typeName.Substring(0, typeName.IndexOf('`'));
            return $"{name}<{string.Join(", ", names)}>";
        }

        /// <summary>
        /// P113 §6. An interface-typed setter's value. Only a generated Neo
        /// class value has a row to place; a C# class that implements the
        /// interface outside Neo has none.
        /// </summary>
        [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull("value")]
        public static NeoGeneratedClassValue? InterfaceValue(object? value, string slotLabel)
        {
            if (value is null)
                return null;
            if (value is not NeoGeneratedClassValue generated)
            {
                throw new ArgumentException(
                    $"{slotLabel} needs a Neo class value, and {NeoDiagnostic.NameOf(value)} is a C# class.",
                    nameof(value));
            }
            return generated;
        }

        /// <summary><see cref="InterfaceValue"/> as a write payload.</summary>
        public static NeoValueWritePayload? InterfaceValueReference(object? value, string slotLabel) =>
            ValueReference(InterfaceValue(value, slotLabel));

        public static T ResolveNativeFunctionReceiver<T>(
            NeoClient client,
            object? receiver,
            IReadOnlyDictionary<string, ReadOnlyClassFactory> readOnlyFactories,
            IReadOnlyDictionary<string, WritableClassFactory> savedFactories,
            string functionName,
            string memberId)
            where T : class
        {
            if (receiver is T typed)
                return typed;
            string? valueId = ValueId(receiver);
            if (!string.IsNullOrEmpty(valueId))
            {
                var resolved = ResolveClassValue(
                    client,
                    valueId!,
                    readOnlyFactories,
                    savedFactories,
                    null,
                    NeoInterfaceResolvers<T>.Resolver);
                if (resolved is T resolvedTyped)
                    return resolvedTyped;
            }
            throw new NeoScript.NSGetterRuntimeError(
                $"Cannot invoke Function '{functionName}' ({memberId}) because receiver type '{NeoDiagnostic.NameOf(receiver)}' is not supported.");
        }

        public static T? ResolveNativeFunctionClassArgument<T>(
            NeoClient client,
            object? value,
            bool required,
            IReadOnlyDictionary<string, ReadOnlyClassFactory> readOnlyFactories,
            IReadOnlyDictionary<string, WritableClassFactory> savedFactories,
            string argumentName)
            where T : class
        {
            if (value is null)
            {
                if (required)
                {
                    throw new NeoScript.NSGetterRuntimeError(
                        $"Native Function argument '{argumentName}' is required.");
                }
                return null;
            }
            if (value is T typed)
                return typed;
            string? valueId = ValueId(value);
            if (!string.IsNullOrEmpty(valueId))
            {
                var resolved = ResolveClassValue(
                    client,
                    valueId!,
                    readOnlyFactories,
                    savedFactories,
                    null,
                    NeoInterfaceResolvers<T>.Resolver);
                if (resolved is T resolvedTyped)
                    return resolvedTyped;
            }
            throw new NeoScript.NSGetterRuntimeError(
                $"Native Function argument '{argumentName}' could not be converted to {NeoDiagnostic.NameOf(typeof(T))}.");
        }

        /// <summary>
        /// P110 §7.3. The class id a generic project native's single type
        /// argument names, which its generated invoker switches on.
        /// </summary>
        public static string TypeArgumentClassId(TypeInfo[]? typeArguments, string functionName)
        {
            if (typeArguments is null)
            {
                throw new NeoTypeArgumentException(
                    $"Native function '{functionName}' was called without its type argument.");
            }
            if (typeArguments[0] is not ClassTypeInfo typeArgument)
            {
                throw new NeoTypeArgumentException(
                    $"Native function '{functionName}' takes a class type argument, not member kind {typeArguments[0].type}.");
            }
            if (typeArgument.typeArguments is not null)
            {
                throw new NeoTypeArgumentException(
                    $"Native function '{functionName}' takes no constructed type argument of class '{typeArgument.classId}'.");
            }
            return typeArgument.classId;
        }

        /// <summary>
        /// P127 §4.2. Whether a generated slot closed over
        /// <typeparamref name="T"/> refuses null. A slot declared <c>T</c>
        /// takes <typeparamref name="T"/>'s own nullability, and one
        /// declared <c>T?</c> is always nullable: generated code names only
        /// authored type parameters.
        /// </summary>
        public static bool ClosedSlotRequired<T>(NeoClient client, bool declaredNullable) =>
            ClosedSlotRequired(client.TypeArguments.Of<T>(), declaredNullable, parameterId: null);

        /// <summary>
        /// P127 §4.2. Whether a generic slot closed over
        /// <paramref name="bound"/> refuses null. A slot declared <c>T</c>
        /// takes the bound type's own nullability. A slot declared <c>T?</c>
        /// on an authored type parameter is always nullable: <c>T?</c> over
        /// <c>int</c> is <c>int?</c>. On a system one it keeps C# 9's "T or
        /// default", so over a non-nullable value type it holds that type.
        /// </summary>
        public static bool ClosedSlotRequired(TypeInfo bound, bool declaredNullable, string? parameterId) =>
            bound.required
                && (!declaredNullable
                    || (NeoTypeRules.IsSystemTypeParameter(parameterId) && NeoTypeRules.IsValueKind(bound.type)));

        /// <summary>
        /// P110 §7.1. Narrows a generic function's result to its type argument
        /// <typeparamref name="T"/>. A constrained result arrives already read;
        /// an unconstrained one converts as an ordinary value of its type.
        /// </summary>
        public static T ReadTypeArgument<T>(
            NeoClient client,
            object? value,
            string name,
            IReadOnlyDictionary<string, ReadOnlyClassFactory> readOnlyFactories,
            IReadOnlyDictionary<string, WritableClassFactory> savedFactories)
        {
            if (TryConvertValue(client, value, readOnlyFactories, savedFactories, out T converted))
                return converted;
            if (value is null)
            {
                throw new NeoTypeArgumentException(
                    $"A generic function returned null for type parameter '{name}', and {NeoDiagnostic.NameOf(typeof(T))} is not nullable.");
            }
            string row = ValueId(value) is { } valueId ? $"Row '{valueId}'" : $"Value of type {NeoDiagnostic.NameOf(value)}";
            throw new NeoTypeArgumentException(
                $"{row} is not a {NeoDiagnostic.NameOf(typeof(T))}, the argument for type parameter '{name}'.");
        }

        /// <summary>
        /// P113 §6. <see cref="ReadTypeArgument{T}"/> for a type parameter an
        /// interface constrains. A row C# passed in comes from the cache; any
        /// other row is built by <typeparamref name="T"/>'s resolver, else by
        /// the constraint's, and then checked to be a <typeparamref name="T"/>.
        /// </summary>
        public static T ReadInterfaceTypeArgument<T, TConstraint>(
            NeoClient client,
            object? value,
            string functionName,
            string name,
            IReadOnlyDictionary<string, ReadOnlyClassFactory> readOnlyFactories,
            IReadOnlyDictionary<string, WritableClassFactory> savedFactories)
            where T : class, TConstraint
            where TConstraint : class
        {
            if (value is T typed)
                return typed;
            if (value is null)
            {
                throw new NeoTypeArgumentException(
                    $"A generic function returned null for type parameter '{name}', and {CSharpTypeName(typeof(T))} is not nullable.");
            }
            string? valueId = ValueId(value);
            if (string.IsNullOrEmpty(valueId))
            {
                throw new NeoTypeArgumentException(
                    $"Value of type {NeoDiagnostic.NameOf(value)} is not a {CSharpTypeName(typeof(T))}, the argument for type parameter '{name}'.");
            }
            InterfaceResolver? ownResolver = NeoInterfaceResolvers<T>.Resolver;
            object? resolved = ResolveClassValue(
                client,
                valueId!,
                readOnlyFactories,
                savedFactories,
                null,
                ownResolver ?? NeoInterfaceResolvers<TConstraint>.Resolver);
            if (resolved is T result)
                return result;
            if (resolved is null && ownResolver is null)
            {
                string rowClass = RowClassName(client, valueId!);
                throw new NeoTypeArgumentException(
                    $"{functionName} returned a {rowClass} row as {CSharpTypeName(typeof(T))}, which the project never names, and {CSharpTypeName(typeof(TConstraint))} doesn't determine {rowClass}. Pass a type argument the project names.");
            }
            throw new NeoTypeArgumentException(
                $"Row '{valueId}' is not a {CSharpTypeName(typeof(T))}, the argument for type parameter '{name}'.");
        }

        private static string RowClassName(NeoClient client, string valueId)
        {
            NeoValueNode? node = null;
            NeoValueOwnership ownership = client.TryGetValueOwnership(valueId, ref node, out NeoValueOwnership existing)
                ? existing
                : NeoValueOwnership.Asset;
            if (client.ReadValue(ownership, valueId, ref node) is not ObjectMemberValue value)
                return $"'{valueId}'";
            string? classId = ResolveClassValueClassId(client, valueId, value);
            if (classId is null)
                return $"'{valueId}'";
            if (!client.TryGetClass(classId, out NeoSchemaClass? schemaClass))
                return $"'{valueId}'";
            return schemaClass.name;
        }

        /// <summary>P112 §8. A value read through a reference, as <typeparamref name="T"/>.</summary>
        internal static T ReadReferenceValue<T>(NeoClient client, object? value)
        {
            // SpriteInfo.Empty is a present value whose Unity projection is null,
            // as it is for a stored SpriteInfo read. A projected Sprite is already T.
            if (typeof(T) == typeof(Sprite) && value is not (null or Sprite))
                return (T)(object)ReadRequiredSprite(client, value, "A reference read a SpriteInfo that resolves to no exported sprite.")!;
            if (TryConvertValue(client, value, null, null, out T converted))
                return converted;
            if (value is null)
                throw new NeoScript.NSGetterRuntimeError($"A reference read null, and {NeoDiagnostic.NameOf(typeof(T))} is not nullable.");
            throw new NeoScript.NSGetterRuntimeError($"A reference read a {NeoDiagnostic.NameOf(value)}, not a {NeoDiagnostic.NameOf(typeof(T))}.");
        }

        /// <summary>An evaluator value as <typeparamref name="T"/>. Null factories resolve classes through the client's own.</summary>
        private static bool TryConvertValue<T>(
            NeoClient client,
            object? value,
            IReadOnlyDictionary<string, ReadOnlyClassFactory>? readOnlyFactories,
            IReadOnlyDictionary<string, WritableClassFactory>? savedFactories,
            out T converted)
        {
            converted = default!;
            if (NeoSequences.TryReadBoxed(client, value, out converted))
                return true;
            if (value is T typed && value is not (NeoScript.NeoBox or NeoScript.NeoTypeValue))
            {
                converted = typed;
                return true;
            }
            if (value is null)
                return default(T) is null;
            Type type = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
            if (ConvertTypeArgument(client, value, type, readOnlyFactories, savedFactories, NeoInterfaceResolvers<T>.Resolver) is not T result)
                return false;
            converted = result;
            return true;
        }

        private static object? ConvertTypeArgument(
            NeoClient client,
            object value,
            Type type,
            IReadOnlyDictionary<string, ReadOnlyClassFactory>? readOnlyFactories,
            IReadOnlyDictionary<string, WritableClassFactory>? savedFactories,
            InterfaceResolver? interfaceResolver)
        {
            // P127 §14. A NeoScript box crosses to C# as the C# value it holds.
            if (value is NeoScript.NeoBox box)
                return ConvertBox(client, box, readOnlyFactories, savedFactories, interfaceResolver);
            if (value is NeoScript.NeoTypeValue typeValue)
            {
                return ClrTypeOf(client, typeValue.Binding)
                    ?? throw new NotSupportedException(
                        $"typeof({NeoTypeNames.Of(typeValue.Binding, client.ProjectDataForRuntime)}) has no C# type in this project.");
            }
            if (value is NeoScript.RuntimeTuple tuple
                && type.IsValueType
                && typeof(System.Runtime.CompilerServices.ITuple).IsAssignableFrom(type))
            {
                int index = 0;
                object projected = ProjectTuple(type, tuple, ref index, client, readOnlyFactories, savedFactories);
                if (index != tuple.Count)
                    throw new NeoTypeArgumentException($"Tuple has {tuple.Count} elements; {NeoDiagnostic.NameOf(type)} consumes {index}.");
                return projected;
            }
            if (type.IsInstanceOfType(value))
                return value;
            if (type.IsGenericType)
            {
                Type definition = type.GetGenericTypeDefinition();
                if (definition == typeof(IReadOnlyList<>) || definition == typeof(INeoReadOnlySet<>)
                    || definition == typeof(IReadOnlyDictionary<,>))
                    return tupleCollectionReaders.GetOrAdd(type, CreateTupleCollectionReader)(
                        client, value, readOnlyFactories, savedFactories);
            }
            if (type == typeof(System.Globalization.NumberStyles))
                return (System.Globalization.NumberStyles)Convert.ToInt32(value);
            if (type.IsEnum)
                return ReadSelectedId(value) is { } optionId ? NeoScriptValueMarshaller.EnumFromOptionId(type, optionId) : null;
            if (type == typeof(NeoDialogueReference))
                return ReadSelectedId(value) is { } dialogueId ? new NeoDialogueReference(client, dialogueId) : null;
            if (value is NeoScript.NSSlotReference reference && typeof(NeoReference).IsAssignableFrom(type))
                return NeoReferenceOf(client, type, reference);
            if (value is NeoVariantReference variant
                && type.IsGenericType
                && type.GetGenericTypeDefinition() == typeof(NeoVariant<>))
                return VariantHandle(client, type, variant);
            if (type == typeof(int))
                return Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
            if (type == typeof(float))
                return Convert.ToSingle(value, System.Globalization.CultureInfo.InvariantCulture);
            if (type == typeof(decimal))
                return value is string text ? NeoDecimalValues.Parse(text) : null;
            if (type == typeof(Vector2))
                return ReadVector2Value(value);
            if (type == typeof(Vector2Int))
                return ReadVector2IntValue(value);
            if (type == typeof(Vector3))
                return ReadVector3Value(value);
            if (type == typeof(Vector3Int))
                return ReadVector3IntValue(value);
            if (type == typeof(Color))
                return ReadColorValue(value);
            if (type == typeof(Sprite))
                return ReadSprite(client, value);
            if (type == typeof(AudioClip))
                return ReadAudioClip(client, value);
            string? valueId = ValueId(value);
            if (string.IsNullOrEmpty(valueId))
                return null;
            return readOnlyFactories is null
                ? client.ResolveRegisteredGeneratedClassValue(valueId!, null, interfaceResolver)
                : ResolveClassValue(client, valueId!, readOnlyFactories, savedFactories!, null, interfaceResolver);
        }

        private delegate object TupleCollectionReader(NeoClient client, object value,
            IReadOnlyDictionary<string, ReadOnlyClassFactory>? readOnlyFactories,
            IReadOnlyDictionary<string, WritableClassFactory>? savedFactories);

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, TupleCollectionReader> tupleCollectionReaders = new();

        private static TupleCollectionReader CreateTupleCollectionReader(Type type)
        {
            Type definition = type.GetGenericTypeDefinition();
            string method = definition == typeof(IReadOnlyList<>) ? nameof(ReadTupleList)
                : definition == typeof(INeoReadOnlySet<>) ? nameof(ReadTupleSet) : nameof(ReadTupleDictionary);
            Type[] arguments = type.GetGenericArguments();
            return (TupleCollectionReader)typeof(NeoGeneratedTypesSupport)
                .GetMethod(method, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .MakeGenericMethod(arguments).CreateDelegate(typeof(TupleCollectionReader));
        }

        private static T ReadTupleCollectionEntry<T>(NeoClient client, object? value,
            IReadOnlyDictionary<string, ReadOnlyClassFactory>? readOnlyFactories,
            IReadOnlyDictionary<string, WritableClassFactory>? savedFactories)
        {
            if (TryConvertValue<T>(client, value, readOnlyFactories, savedFactories, out T result))
                return result;
            throw new NeoTypeArgumentException($"Tuple collection entry cannot convert to {NeoDiagnostic.NameOf(typeof(T))}.");
        }

        private static object ReadTupleList<T>(NeoClient client, object value,
            IReadOnlyDictionary<string, ReadOnlyClassFactory>? readOnlyFactories,
            IReadOnlyDictionary<string, WritableClassFactory>? savedFactories) =>
            ReadScriptList(value, entry => ReadTupleCollectionEntry<T>(client, entry, readOnlyFactories, savedFactories));

        private static object ReadTupleSet<T>(NeoClient client, object value,
            IReadOnlyDictionary<string, ReadOnlyClassFactory>? readOnlyFactories,
            IReadOnlyDictionary<string, WritableClassFactory>? savedFactories) =>
            ReadScriptSet(value, entry => ReadTupleCollectionEntry<T>(client, entry, readOnlyFactories, savedFactories));

        private static object ReadTupleDictionary<TKey, T>(NeoClient client, object value,
            IReadOnlyDictionary<string, ReadOnlyClassFactory>? readOnlyFactories,
            IReadOnlyDictionary<string, WritableClassFactory>? savedFactories) where TKey : notnull =>
            ReadScriptDictionary(value,
                key => ReadTupleCollectionEntry<TKey>(client, key, readOnlyFactories, savedFactories),
                entry => ReadTupleCollectionEntry<T>(client, entry, readOnlyFactories, savedFactories));

        internal static T ReadStoredTuple<T>(NeoClient client, NeoMemberTuple node)
        {
            if (HoldsObjectElement(client, node.member))
                return (T)ReadObjectTuple(client, node.member, node.value as ArrayMemberValue, node.ownership, typeof(T))!;
            if (TryConvertValue<T>(client, node.ReadTuple(), null, null, out T result))
                return result;
            throw new NeoTypeArgumentException($"Tuple member '{node.member.name}' cannot convert to {NeoDiagnostic.NameOf(typeof(T))}.");
        }

        /// <summary>Projects an evaluator tuple once through a generated, statically typed converter.</summary>
        public static T ReadTuple<T>(object? value, int arity, Func<object, T> project)
        {
            if (value is not NeoScript.RuntimeTuple tuple)
                throw new NeoScript.NSGetterRuntimeError("Expected a tuple value.");
            if (tuple.Count != arity)
                throw new NeoScript.NSGetterRuntimeError($"Tuple has {tuple.Count} elements; expected {arity}.");
            return project(tuple);
        }

        /// <summary>Reads a fixed tuple position for a generated converter.</summary>
        public static object? TupleElement(object tuple, int index) => ((NeoScript.RuntimeTuple)tuple)[index];

        private interface ITupleProjector
        {
            int Arity
            {
                get;
            }
            object ReadStored(in StoredTuple source);
            object Read(NeoScript.RuntimeTuple tuple, ref int index, NeoClient client,
                IReadOnlyDictionary<string, ReadOnlyClassFactory>? readOnlyFactories,
                IReadOnlyDictionary<string, WritableClassFactory>? savedFactories);
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, ITupleProjector> tupleProjectors = new();

        private static ITupleProjector TupleProjectorFor(Type type) => tupleProjectors.GetOrAdd(type, tupleType =>
        {
            Type[] arguments = tupleType.GetGenericArguments();
            Type definition = arguments.Length switch
            {
                1 => typeof(TupleProjector<>),
                2 => typeof(TupleProjector<,>),
                3 => typeof(TupleProjector<,,>),
                4 => typeof(TupleProjector<,,,>),
                5 => typeof(TupleProjector<,,,,>),
                6 => typeof(TupleProjector<,,,,,>),
                7 => typeof(TupleProjector<,,,,,,>),
                8 => typeof(TupleProjector<,,,,,,,>),
                _ => throw new NeoTypeArgumentException($"Unsupported value tuple type '{tupleType}'."),
            };
            return (ITupleProjector)Activator.CreateInstance(definition.MakeGenericType(arguments))!;
        });

        private static object ProjectTuple(
            Type type, NeoScript.RuntimeTuple tuple, ref int index, NeoClient client,
            IReadOnlyDictionary<string, ReadOnlyClassFactory>? readOnlyFactories,
            IReadOnlyDictionary<string, WritableClassFactory>? savedFactories) =>
            TupleProjectorFor(type).Read(tuple, ref index, client, readOnlyFactories, savedFactories);

        private static T ProjectTupleElement<T>(NeoScript.RuntimeTuple tuple, ref int index, NeoClient client,
            IReadOnlyDictionary<string, ReadOnlyClassFactory>? readOnlyFactories,
            IReadOnlyDictionary<string, WritableClassFactory>? savedFactories)
        {
            if (index >= tuple.Count)
                throw new NeoTypeArgumentException("Tuple has too few elements.");
            object? value = tuple[index++];
            if (value is null)
            {
                if (default(T) is not null)
                    throw new NeoTypeArgumentException($"Tuple element {index} is null for {NeoDiagnostic.NameOf(typeof(T))}.");
                return default!;
            }
            object? converted = ConvertTypeArgument(client, value, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), readOnlyFactories, savedFactories, null);
            return converted is T result ? result : throw new NeoTypeArgumentException($"Tuple element {index} cannot convert to {NeoDiagnostic.NameOf(typeof(T))}.");
        }

        private sealed class TupleProjector<T1> : ITupleProjector
        {
            public int Arity => 1;
            public object ReadStored(in StoredTuple source) =>
                new ValueTuple<T1>(source.At<T1>(0));

            public object Read(NeoScript.RuntimeTuple tuple, ref int index, NeoClient client,
                IReadOnlyDictionary<string, ReadOnlyClassFactory>? readOnlyFactories,
                IReadOnlyDictionary<string, WritableClassFactory>? savedFactories) =>
                new ValueTuple<T1>(
                    ProjectTupleElement<T1>(tuple, ref index, client, readOnlyFactories, savedFactories));
        }

        private sealed class TupleProjector<T1, T2> : ITupleProjector
        {
            public int Arity => 2;
            public object ReadStored(in StoredTuple source) =>
                new ValueTuple<T1, T2>(source.At<T1>(0), source.At<T2>(1));

            public object Read(NeoScript.RuntimeTuple tuple, ref int index, NeoClient client,
                IReadOnlyDictionary<string, ReadOnlyClassFactory>? readOnlyFactories,
                IReadOnlyDictionary<string, WritableClassFactory>? savedFactories) =>
                new ValueTuple<T1, T2>(
                    ProjectTupleElement<T1>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T2>(tuple, ref index, client, readOnlyFactories, savedFactories));
        }

        private sealed class TupleProjector<T1, T2, T3> : ITupleProjector
        {
            public int Arity => 3;
            public object ReadStored(in StoredTuple source) =>
                new ValueTuple<T1, T2, T3>(source.At<T1>(0), source.At<T2>(1), source.At<T3>(2));

            public object Read(NeoScript.RuntimeTuple tuple, ref int index, NeoClient client,
                IReadOnlyDictionary<string, ReadOnlyClassFactory>? readOnlyFactories,
                IReadOnlyDictionary<string, WritableClassFactory>? savedFactories) =>
                new ValueTuple<T1, T2, T3>(
                    ProjectTupleElement<T1>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T2>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T3>(tuple, ref index, client, readOnlyFactories, savedFactories));
        }

        private sealed class TupleProjector<T1, T2, T3, T4> : ITupleProjector
        {
            public int Arity => 4;
            public object ReadStored(in StoredTuple source) =>
                new ValueTuple<T1, T2, T3, T4>(source.At<T1>(0), source.At<T2>(1), source.At<T3>(2), source.At<T4>(3));

            public object Read(NeoScript.RuntimeTuple tuple, ref int index, NeoClient client,
                IReadOnlyDictionary<string, ReadOnlyClassFactory>? readOnlyFactories,
                IReadOnlyDictionary<string, WritableClassFactory>? savedFactories) =>
                new ValueTuple<T1, T2, T3, T4>(
                    ProjectTupleElement<T1>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T2>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T3>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T4>(tuple, ref index, client, readOnlyFactories, savedFactories));
        }

        private sealed class TupleProjector<T1, T2, T3, T4, T5> : ITupleProjector
        {
            public int Arity => 5;
            public object ReadStored(in StoredTuple source) =>
                new ValueTuple<T1, T2, T3, T4, T5>(source.At<T1>(0), source.At<T2>(1), source.At<T3>(2), source.At<T4>(3), source.At<T5>(4));

            public object Read(NeoScript.RuntimeTuple tuple, ref int index, NeoClient client,
                IReadOnlyDictionary<string, ReadOnlyClassFactory>? readOnlyFactories,
                IReadOnlyDictionary<string, WritableClassFactory>? savedFactories) =>
                new ValueTuple<T1, T2, T3, T4, T5>(
                    ProjectTupleElement<T1>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T2>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T3>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T4>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T5>(tuple, ref index, client, readOnlyFactories, savedFactories));
        }

        private sealed class TupleProjector<T1, T2, T3, T4, T5, T6> : ITupleProjector
        {
            public int Arity => 6;
            public object ReadStored(in StoredTuple source) =>
                new ValueTuple<T1, T2, T3, T4, T5, T6>(source.At<T1>(0), source.At<T2>(1), source.At<T3>(2), source.At<T4>(3), source.At<T5>(4), source.At<T6>(5));

            public object Read(NeoScript.RuntimeTuple tuple, ref int index, NeoClient client,
                IReadOnlyDictionary<string, ReadOnlyClassFactory>? readOnlyFactories,
                IReadOnlyDictionary<string, WritableClassFactory>? savedFactories) =>
                new ValueTuple<T1, T2, T3, T4, T5, T6>(
                    ProjectTupleElement<T1>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T2>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T3>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T4>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T5>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T6>(tuple, ref index, client, readOnlyFactories, savedFactories));
        }

        private sealed class TupleProjector<T1, T2, T3, T4, T5, T6, T7> : ITupleProjector
        {
            public int Arity => 7;
            public object ReadStored(in StoredTuple source) =>
                new ValueTuple<T1, T2, T3, T4, T5, T6, T7>(source.At<T1>(0), source.At<T2>(1), source.At<T3>(2), source.At<T4>(3), source.At<T5>(4), source.At<T6>(5), source.At<T7>(6));

            public object Read(NeoScript.RuntimeTuple tuple, ref int index, NeoClient client,
                IReadOnlyDictionary<string, ReadOnlyClassFactory>? readOnlyFactories,
                IReadOnlyDictionary<string, WritableClassFactory>? savedFactories) =>
                new ValueTuple<T1, T2, T3, T4, T5, T6, T7>(
                    ProjectTupleElement<T1>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T2>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T3>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T4>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T5>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T6>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T7>(tuple, ref index, client, readOnlyFactories, savedFactories));
        }

        private sealed class TupleProjector<T1, T2, T3, T4, T5, T6, T7, T8> : ITupleProjector where T8 : struct
        {
            public int Arity => 8;
            public object ReadStored(in StoredTuple source) =>
                new ValueTuple<T1, T2, T3, T4, T5, T6, T7, T8>(source.At<T1>(0), source.At<T2>(1), source.At<T3>(2), source.At<T4>(3), source.At<T5>(4), source.At<T6>(5), source.At<T7>(6), source.At<T8>(7));

            public object Read(NeoScript.RuntimeTuple tuple, ref int index, NeoClient client,
                IReadOnlyDictionary<string, ReadOnlyClassFactory>? readOnlyFactories,
                IReadOnlyDictionary<string, WritableClassFactory>? savedFactories) =>
                new ValueTuple<T1, T2, T3, T4, T5, T6, T7, T8>(
                    ProjectTupleElement<T1>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T2>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T3>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T4>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T5>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T6>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    ProjectTupleElement<T7>(tuple, ref index, client, readOnlyFactories, savedFactories),
                    (T8)TupleProjectorFor(typeof(T8)).Read(tuple, ref index, client, readOnlyFactories, savedFactories));
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Func<NeoClient, string, LookupMember?, NeoReference>> nestedReferenceFactories = new();

        internal static void RegisterReference<T>() =>
            nestedReferenceFactories[typeof(NeoReference<T>)] = CreateReference<T>;

        private static NeoReference CreateReference<T>(NeoClient client, string targetId, LookupMember? holder) =>
            new NeoReference<T>(client, targetId, holder, null);

        /// <summary>A nested reference's value (§3.1): the reference its slot stores, as <paramref name="type"/>.</summary>
        private static object NeoReferenceOf(NeoClient client, Type type, NeoScript.NSSlotReference reference)
        {
            LookupMember? holder = reference.MemberId is { } memberId && client.TryGetMember(memberId, out Member? member)
                ? member as LookupMember
                : null;
            if (!nestedReferenceFactories.TryGetValue(type, out var create))
            {
                CloseRegistration(NeoGenericBindings.RegisterReference<object>, type.GetGenericArguments());
                create = nestedReferenceFactories[type];
            }
            return create(client, reference.TargetId, holder);
        }

        internal static string? ResolveClassValueClassId(
            NeoClient client,
            string valueId,
            ObjectMemberValue value)
        {
            if (!string.IsNullOrEmpty(value.classId))
                return value.classId;
            return client.TryInferMemberForValueId(valueId, out Member? member)
                && member is ClassMember placement
                && placement.TryGetDeclaredClassId(out string declaredClassId)
                ? declaredClassId : null;
        }

        private static bool TryResolveCollectionEntryMember(
            NeoClient client,
            Member? member,
            out Member? entryMember)
        {
            string? entryMemberId = member switch
            {
                ListMember list => list.entryMemberId,
                DictionaryMember dictionary => dictionary.entryMemberId,
                _ => null,
            };
            if (member is LookupMember { collectionMemberId: { } } lookup
                && client.TryGetMember(
                    lookup.collectionMemberId,
                    out Member? collectionMember))
            {
                return TryResolveCollectionEntryMember(
                    client,
                    collectionMember,
                    out entryMember);
            }

            if (string.IsNullOrEmpty(entryMemberId)
                || !client.TryGetMember(entryMemberId!, out Member? resolved))
            {
                entryMember = null;
                return false;
            }

            entryMember = resolved;
            return true;
        }

        private static bool TryReadVectorComponents(
            object value,
            bool zRequired,
            out double x,
            out double y,
            out double z)
        {
            x = 0;
            y = 0;
            z = 0;
            if (value is IDictionary<string, object?> dict)
            {
                if (dict.Count != (zRequired ? 3 : 2))
                    return false;
                return TryReadDouble(dict.TryGetValue("x", out var xv) ? xv : null, out x)
                    && TryReadDouble(dict.TryGetValue("y", out var yv) ? yv : null, out y)
                    && (!zRequired || TryReadDouble(dict.TryGetValue("z", out var zv) ? zv : null, out z));
            }
            if (value is JObject obj)
            {
                if (obj.Count != (zRequired ? 3 : 2))
                    return false;
                return TryReadDouble(obj["x"], out x)
                    && TryReadDouble(obj["y"], out y)
                    && (!zRequired || TryReadDouble(obj["z"], out z));
            }
            return false;
        }

        private static bool TryReadColorComponents(
            object value,
            out float r,
            out float g,
            out float b,
            out float a)
        {
            r = 0;
            g = 0;
            b = 0;
            a = 0;
            if (value is IDictionary<string, object?> dict)
            {
                if (dict.Count != 4)
                    return false;
                return TryReadFloat(dict.TryGetValue("r", out var rv) ? rv : null, out r)
                    && TryReadFloat(dict.TryGetValue("g", out var gv) ? gv : null, out g)
                    && TryReadFloat(dict.TryGetValue("b", out var bv) ? bv : null, out b)
                    && TryReadFloat(dict.TryGetValue("a", out var av) ? av : null, out a);
            }
            if (value is JObject obj)
            {
                if (obj.Count != 4)
                    return false;
                return TryReadFloat(obj["r"], out r)
                    && TryReadFloat(obj["g"], out g)
                    && TryReadFloat(obj["b"], out b)
                    && TryReadFloat(obj["a"], out a);
            }
            return false;
        }

        private static bool TryReadDouble(object? value, out double result)
        {
            switch (value)
            {
                case float f:
                    result = f;
                    return !float.IsNaN(f) && !float.IsInfinity(f);
                case double d:
                    result = d;
                    return !double.IsNaN(result) && !double.IsInfinity(result);
                case int i:
                    result = i;
                    return true;
                case long l:
                    result = l;
                    return true;
                case JValue token:
                    return TryReadDouble(token.Value, out result);
                default:
                    result = 0;
                    return false;
            }
        }

        private static bool TryReadFloat(object? value, out float result)
        {
            switch (value)
            {
                case float f:
                    result = f;
                    return !float.IsNaN(f) && !float.IsInfinity(f);
                case double d:
                    result = (float)d;
                    return !float.IsNaN(result) && !float.IsInfinity(result);
                case int i:
                    result = i;
                    return true;
                case long l:
                    result = l;
                    return true;
                case JValue token:
                    return TryReadFloat(token.Value, out result);
                default:
                    result = 0;
                    return false;
            }
        }

        [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(value))]
        public static NeoValueWritePayload? ValueReference(
            INeoValueReference? value)
        {
            return value is null
                ? null
                : NeoValueWritePayload.FromValueReference(
                    LookupSelectionId(value.valueId),
                    value);
        }

        /// <summary>
        /// Deep-clones a generated Class value into a new parentless Session
        /// graph. The returned writable node preserves the source's runtime
        /// Class while every owned row has a fresh value id.
        /// </summary>
        public static NeoMemberClassWritable CloneClassValue(
            NeoClient client,
            INeoValueReference source)
        {
            if (source is null || string.IsNullOrEmpty(source.valueId))
            {
                throw new ArgumentNullException(
                    nameof(source),
                    "Cannot clone a Class value without a backing value id.");
            }
            NeoValueOwnership sourceOwnership = source is NeoGeneratedClassValue generated
                ? generated.ValueOwnership
                : (client.TryGetValueOwnership(source.valueId!, out var inferredOwnership)
                    ? inferredOwnership
                    : NeoValueOwnership.Asset);
            string clonedValueId = client.CloneValueReference(
                source.valueId!,
                sourceOwnership,
                (source as NeoGeneratedClassValue)?.BackingMember);
            if (!client.TryGetValue(clonedValueId, out ObjectMemberValue? clone))
            {
                throw new InvalidOperationException(
                    $"Cloned Class value '{clonedValueId}' has no object value row.");
            }
            string? clonedClassId = ResolveClassValueClassId(client, clonedValueId, clone);
            if (string.IsNullOrEmpty(clonedClassId))
            {
                throw new InvalidOperationException(
                    $"Cloned Class value '{clonedValueId}' has no resolvable runtime classId.");
            }
            return new NeoMemberClassWritable(
                client,
                UnplacedClassMember(client, clonedClassId!, null, clone),
                clonedValueId,
                NeoValueOwnership.Session);
        }

        public static void SetValue(
            NeoMemberClassWritable node,
            string key,
            NeoValueWritePayload? value)
        {
            node.SetSerializedValue(key, value);
        }

        /// <summary>
        /// Writable view over a (possibly read-only) Class node. Generated
        /// classes use the overload with an inherited ownership context when
        /// inherited members should resolve storage from the concrete owner.
        /// </summary>
        public static NeoMemberClassWritable AsWritable(NeoMemberClass node)
        {
            return node.AsWritableView();
        }

        public static NeoMemberClassWritable AsWritable(
            NeoMemberClass node,
            NeoValueOwnership inheritedOwnership)
        {
            return node.AsWritableView(inheritedOwnership);
        }

        public static void SetValue(
            NeoMemberDictionaryWritable node,
            string key,
            NeoValueWritePayload? value)
        {
            node.SetSerialized(key, value);
        }

        public static void AddValue(
            NeoMemberListWritable node,
            NeoValueWritePayload? value)
        {
            node.AddSerialized(value);
        }

        public static void SetValue(
            NeoMemberListWritable node,
            int index,
            NeoValueWritePayload? value)
        {
            node.SetSerialized(index, value);
        }

        /// <summary>
        /// Generated low-level constructor entry point: a pre-built row graph
        /// published as one Session instance.
        ///
        /// <para>This overload is called from generated C#, which is by
        /// definition the OUTERMOST construction frame — there is no ambient
        /// NeoScript context to inherit, so a fresh evaluation context is
        /// seeded and the depth cap counts from zero. Every path that runs
        /// inside an ongoing construction goes through
        /// <see cref="CreateWritableClassValueCore"/> (or
        /// <see cref="CreateSuppliedClassValue"/>) with the caller's live
        /// scope instead, so no recursion can silently re-seed the guards.
        /// </para>
        /// </summary>
        public static NeoMemberClassWritable CreateWritableClassValue(
            NeoClient client,
            string classId,
            Dictionary<string, string> value,
            IReadOnlyList<MemberValue> valueRows)
        {
            return CreateWritableClassValueCore(
                client,
                classId,
                value,
                valueRows,
                new NeoConstructionScope(client, null));
        }

        /// <summary>
        /// P61 declaration-only validation seam. Animation definitions are
        /// validated before a concrete owner instance exists, but a
        /// declaration list may contain an init-backed Class row. Evaluate a
        /// self-contained initializer into a temporary Session graph so the
        /// validator sees the same concrete class and fields a real instance
        /// would receive. Parameterized declaration rows cannot be invoked
        /// honestly without their enclosing constructor arguments, so callers
        /// defer those rows until a real instance supplies the parameters.
        /// </summary>
        internal sealed class DeclarationValidationMaterialization : IDisposable
        {
            private NeoClient? client;
            private readonly string? temporarySessionRootId;

            internal DeclarationValidationMaterialization(
                NeoClient client,
                NeoMemberClass value,
                string? temporarySessionRootId)
            {
                this.client = client;
                this.temporarySessionRootId = temporarySessionRootId;
                Value = value;
            }

            internal NeoMemberClass Value
            {
                get;
            }

            public void Dispose()
            {
                NeoClient? activeClient = client;
                if (activeClient is null)
                    return;
                client = null;
                ReleaseValidationMaterialization(
                    activeClient,
                    temporarySessionRootId);
            }
        }

        internal static DeclarationValidationMaterialization?
            TryResolveDeclarationForValidation(
                NeoClient client,
                NeoMemberClass declaration)
        {
            if (string.IsNullOrEmpty(declaration.overrideValueId)
                || !client.TryGetValue(
                    declaration.overrideValueId!,
                    out MemberValue? declarationRow)
                || declarationRow.init is null)
            {
                return new DeclarationValidationMaterialization(
                    client,
                    declaration,
                    temporarySessionRootId: null);
            }

            InitializerBody init = declarationRow.init;
            if (init.compiled?.parameters is { Length: > 2 })
            {
                return null;
            }
            if (declaration.member is not ClassMember classMember)
            {
                throw new InvalidOperationException(
                    $"Initializer-backed declaration row '{declarationRow.id}' is not owned by a Class member.");
            }

            var scope = new NeoConstructionScope(client, null);
            // This initializer creates the declaration object; its nested construction
            // supplies the closure owner when it evaluates that object's field defaults.
            object? produced = scope.EvaluateInitializer(classMember, init, genericEnv: null);
            NeoConstructorValueReference? reference = scope.ValueReference(produced);
            if (reference is null || string.IsNullOrEmpty(reference.Value.valueId))
            {
                throw new InvalidOperationException(
                    $"Initializer-backed Class declaration row '{declarationRow.id}' produced no Neo value.");
            }
            NeoValueOwnership ownership = reference.Value.ownership
                ?? (client.TryGetValueOwnership(
                    reference.Value.valueId,
                    out NeoValueOwnership inferred)
                        ? inferred
                        : throw new InvalidOperationException(
                            $"Initializer-backed Class declaration row '{declarationRow.id}' produced missing value '{reference.Value.valueId}'."));
            var resolved = new NeoMemberClassWritable(
                client,
                classMember,
                reference.Value.valueId,
                ownership);
            string? temporarySessionRootId =
                ownership == NeoValueOwnership.Session
                && scope.IsAllocatedSessionRoot(reference.Value.valueId)
                    ? reference.Value.valueId
                    : null;
            return new DeclarationValidationMaterialization(
                client,
                resolved,
                temporarySessionRootId);
        }

        /// <summary>
        /// Reclaims a graph created solely for declaration validation. Existing
        /// Asset/Save/Session references never receive a cleanup id and are
        /// therefore left untouched.
        /// </summary>
        private static void ReleaseValidationMaterialization(
            NeoClient client,
            string? temporarySessionRootId)
        {
            if (string.IsNullOrEmpty(temporarySessionRootId))
                return;
            IReadOnlyCollection<string> removed =
                client.RemoveTemporaryWritableValueGraph(
                    NeoValueOwnership.Session,
                    temporarySessionRootId!);
            if (removed.Count > 0)
            {
                client.DisposeWrappersTouchingRows(removed);
            }
        }

        private static NeoMemberClassWritable CreateWritableClassValueCore(
            NeoClient client,
            string classId,
            Dictionary<string, string> value,
            IReadOnlyList<MemberValue> valueRows,
            NeoConstructionScope scope,
            bool requireCompleteRoot = true)
        {
            RuntimeConstructedClassValue constructed =
                CreateWritableClassValueDataCore(
                    client,
                    classId,
                    value,
                    valueRows,
                    scope,
                    requireCompleteRoot);
            return new NeoMemberClassWritable(
                client,
                constructed.member,
                constructed.value.id,
                NeoValueOwnership.Session);
        }

        private static RuntimeConstructedClassValue
            CreateWritableClassValueDataCore(
            NeoClient client,
            string classId,
            Dictionary<string, string> value,
            IReadOnlyList<MemberValue> valueRows,
            NeoConstructionScope scope,
            bool requireCompleteRoot = true,
            bool trustedRuntimeRows = false,
            RuntimeClassPlan? trustedRootPlan = null,
            (ObjectMemberValue row, bool usesOwnBindings)? declarationRoot = null,
            Dictionary<string, TypeBinding>? genericBindings = null)
        {
            using var listenerCapture = client.BeginConstructionListeners(onlyIfNeeded: true);
            if (!trustedRuntimeRows)
            {
                ValidateConstructibleNeoSchemaClass(client, classId);
            }
            NeoTimestamp nowIso = scope.ExistingEvaluationContext is { } timestampContext
                ? timestampContext.allocationTracker.ConstructionTimestamp
                : NeoTimestamp.Now();
            List<MemberValue> rows;
            Dictionary<string, string> rootFields;
            if (trustedRootPlan is null)
            {
                rows = new List<MemberValue>(valueRows);
                rootFields = new Dictionary<string, string>(value);
            }
            else
            {
                // The row appends its defaulted members' rows, then the root.
                rows = new List<MemberValue>(valueRows.Count + trustedRootPlan.defaultedMemberCount + 1);
                rows.AddRange(valueRows);
                // The row adds its defaulted members to these fields.
                rootFields = new Dictionary<string, string>(value.Count + trustedRootPlan.defaultedMemberCount);
                foreach (KeyValuePair<string, string> field in value)
                    rootFields.Add(field.Key, field.Value);
            }
            if (scope.ReplayDefaultRoot)
            {
                scope.ReplayDefaultRoot = false;
                client.BindReplayDefaultRoot(rootFields);
            }
            var parentRow = CreateWritableClassValueRow(
                client,
                classId,
                // The row owns its payload; the caller keeps its dictionary.
                rootFields,
                rows,
                nowIso,
                scope,
                // The root's canonical path. PrepareConstructedGraph anchors
                // its own traversal at `root.classId` and extends it the same
                // way, so every ownership key recorded below lands on the key
                // the preflight later looks up.
                classId,
                classPlan: trustedRootPlan,
                declarationRoot: declarationRoot);
            // Immutable replay below closes the root's `T` through its stamp.
            parentRow.genericBindings ??= genericBindings;
            rows.Add(parentRow);

            List<MemberValue>? placedImports = PrepareConstructedGraph(
                client,
                parentRow,
                rows,
                scope,
                requireCompleteRoot,
                trustedRuntimeRows,
                trustedRootPlan);
            client.PublishConstructedSessionRows(rows);
            if (placedImports is not null)
                client.SetWritableValues(NeoValueOwnership.Session, placedImports);
            ClassMember factoryMember = trustedRuntimeRows
                ? (trustedRootPlan ?? ResolveRuntimeClassPlan(client, classId))
                    .factoryMember
                : UnplacedClassMember(client, classId, null, parentRow);
            client.ResolveConstructedListenerDefaults(parentRow, factoryMember);
            listenerCapture?.Complete(parentRow.id);
            // An unfinished root (a declared constructor's member
            // initializers, a validation graph) replays once it is finished.
            if (!requireCompleteRoot)
                return new RuntimeConstructedClassValue(parentRow, factoryMember);
            ReplayImmutableMembers(client, parentRow, scope.ExistingEvaluationContext);
            if (!client.TryGetValue(NeoValueOwnership.Session, parentRow.id, out ObjectMemberValue? current))
                throw new InvalidOperationException($"Runtime construction lost root '{parentRow.id}'.");
            return new RuntimeConstructedClassValue(current!, factoryMember);
        }

        /// <summary>
        /// Materializes generated public-constructor arguments through the
        /// same recursive, atomic supplied-value path as NeoScript
        /// <c>new Class(...)</c>. Optional null arguments are omitted, while
        /// null entries inside collections retain their position/key as an
        /// explicit nullable value row.
        ///
        /// <para>Like the row-graph overload above, this is a generated-C#
        /// entry point and therefore the outermost construction frame: a fresh
        /// evaluation context is seeded because there is no caller context to
        /// inherit.</para>
        /// </summary>
        public static NeoMemberClassWritable CreateWritableClassValue(
            NeoClient client,
            string classId,
            params NeoGeneratedConstructorValue[] suppliedValues)
        {
            if (client is null)
                throw new ArgumentNullException(nameof(client));
            if (classId is null)
                throw new ArgumentNullException(nameof(classId));
            suppliedValues ??= Array.Empty<NeoGeneratedConstructorValue>();
            AssertMemberWiseConstructionIsAvailable(client, classId);
            // Generated constructors for classes without their own declaration
            // pass member values here. Apply those values after the base body.
            if (HasImplicitBaseConstructor(client, classId))
            {
                return EvaluateDeclaredConstructor(
                    client, classId, null, Array.Empty<NeoDeclaredConstructorArgument>(), suppliedValues);
            }
            List<RuntimeConstructorField> fields = BuildGeneratedConstructorFields(
                suppliedValues,
                nameof(suppliedValues));
            return CreateSuppliedClassValue(
                client,
                new ClassTypeInfo
                {
                    type = MemberKind.Class,
                    required = true,
                    classId = classId,
                },
                fields,
                value => GeneratedValueReference(client, value));
        }

        /// <summary>
        /// Converts generated-C# constructor values into the runtime's field
        /// shape. Shared by the member-wise factory and the
        /// declared-constructor seam so the two reject a null descriptor
        /// identically rather than one of them dereferencing it.
        /// </summary>
        private static List<RuntimeConstructorField> BuildGeneratedConstructorFields(
            NeoGeneratedConstructorValue[] suppliedValues,
            string parameterName)
        {
            var fields = new List<RuntimeConstructorField>(suppliedValues.Length);
            foreach (NeoGeneratedConstructorValue supplied in suppliedValues)
            {
                if (supplied is null)
                {
                    throw new ArgumentException(
                        "Generated constructor arguments cannot contain null descriptors.",
                        parameterName);
                }
                fields.Add(new RuntimeConstructorField
                {
                    schemaKey = supplied.schemaKey,
                    memberId = supplied.memberId,
                    value = supplied.value,
                });
            }
            return fields;
        }

        /// <summary>
        /// Applies the generated-C# "null means omitted" rule, matching the
        /// same test in <see cref="CreateSuppliedClassValue"/>: an optional
        /// member handed a null was never supplied by the caller, so its
        /// ordinary initializer and default behavior stands rather than being
        /// cleared. A required member keeps its null so the write path reports
        /// it against the member instead of silently dropping the field.
        /// </summary>
        private static List<RuntimeConstructorField> OmitUnsuppliedOptionalFields(
            IReadOnlyList<RuntimeConstructorField> fields,
            IReadOnlyDictionary<string, Member> membersBySchemaKey)
        {
            var supplied = new List<RuntimeConstructorField>(fields.Count);
            for (int fieldIndex = 0; fieldIndex < fields.Count; fieldIndex++)
            {
                RuntimeConstructorField field = fields[fieldIndex];
                Member member = membersBySchemaKey[field.schemaKey];
                if (field.value is null
                    && !RequiresRuntimeConstructorArgument(member))
                {
                    continue;
                }
                supplied.Add(field);
            }
            return supplied;
        }

        private static NeoConstructorValueReference?
            GeneratedValueReference(NeoClient client, object? value)
        {
            if (value is INeoValueReference reference
                && !string.IsNullOrEmpty(reference.valueId))
            {
                NeoValueOwnership? ownership = value is NeoGeneratedClassValue generated
                    ? generated.ValueOwnership
                    : client.TryGetValueOwnership(
                        reference.valueId!,
                        out NeoValueOwnership inferred)
                            ? inferred
                            : null;
                return new NeoConstructorValueReference(
                    reference.valueId!,
                    ownership);
            }
            if (value is NeoValueWritePayload payload
                && payload.isValueReference)
            {
                string? valueId = payload.valueReference?.valueId
                    ?? payload.valueId;
                if (string.IsNullOrEmpty(valueId))
                    return null;
                NeoValueOwnership? ownership =
                    payload.valueReference is NeoGeneratedClassValue generated
                        ? generated.ValueOwnership
                        : client.TryGetValueOwnership(
                            valueId!,
                            out NeoValueOwnership inferred)
                                ? inferred
                                : null;
                return new NeoConstructorValueReference(
                    valueId!,
                    ownership);
            }
            return null;
        }

        private sealed class PendingConstructorReference
        {
            internal string sourceValueId = null!;
            internal NeoValueOwnership sourceOwnership;
            internal Member member = null!;
            internal string path = null!;
            internal string? expectedMapKey;
            internal string? expectedContainerId;
            internal string parentValueId = null!;
            internal Action<string>? replaceValueId;
            internal ObjectMemberValue? keyParent;
        }

        private static void ValidateConstructibleNeoSchemaClass(
            NeoClient client,
            string classId)
        {
            if (!client.TryGetClass(classId, out NeoSchemaClass? schemaClass))
            {
                throw new InvalidOperationException(
                    $"Cannot construct missing Class '{classId}'.");
            }
            if (schemaClass!.IsAbstract)
            {
                throw new InvalidOperationException(
                    $"Cannot construct abstract Class '{schemaClass.name}'.");
            }
            if (client.TryResolveSchemaClassAllowedOwnership(
                    classId,
                    out NeoValueOwnership ownership)
                && ownership == NeoValueOwnership.Asset)
            {
                throw new InvalidOperationException(
                    $"Cannot construct immutable-only Class '{schemaClass.name}'.");
            }
            // Also validates inheritance, closed generic bindings, and merged
            // schema integrity before any Session row can be published.
            _ = ResolveMergedSchema(client, classId);
        }

        /// <summary>
        /// Validates and normalizes the complete generated/runtime constructor
        /// graph before publication. Existing owned Class references use the
        /// ordinary Session import funnel, while every freshly staged row is
        /// schema-shaped, singly owned, partition-stamped and placed (P127
        /// §12.1) first.
        /// </summary>
        private static List<MemberValue>? PrepareConstructedGraph(
            NeoClient client,
            ObjectMemberValue root,
            List<MemberValue> rows,
            NeoConstructionScope scope,
            bool requireCompleteRoot = true,
            bool trustedMaterialization = false,
            RuntimeClassPlan? trustedRootPlan = null)
        {
            ConstructedGraphScratch scratch = ConstructedGraphScratch.Rent();
            try
            {
                PrepareConstructedGraph(
                    scratch,
                    client,
                    root,
                    rows,
                    scope,
                    requireCompleteRoot,
                    trustedMaterialization,
                    trustedRootPlan);
                return NeoTypeSources.PlaceConstructed(
                    client, root, rows, scratch.stagedById,
                    trustedMaterialization && scratch.LocalConstruction);
            }
            finally
            {
                ConstructedGraphScratch.Return(scratch);
            }
        }

        /// <summary>
        /// The graph walk's collections, reused between walks. A construction
        /// nested inside another, or one too large to clear cheaply, gets its own.
        /// </summary>
        private sealed class ConstructedGraphScratch
        {
            private const int MaxPooledRows = 64;

            // Evaluation is single-threaded, so one free instance serves every client.
            private static ConstructedGraphScratch? free;

            internal bool LocalConstruction;
            internal readonly Dictionary<string, MemberValue> stagedById = new();
            internal readonly HashSet<string> reachableStagedIds = new();
            internal readonly Dictionary<string, string> ownedByPath = new();
            internal Dictionary<string, string> parentByChildId = new();
            internal readonly List<PendingConstructorReference> pending = new();
            internal readonly HashSet<string> traversal = new();
            internal readonly List<(string valueId, Member member)> attachedRoots = new();
            internal readonly Stack<(string valueId, Member? member)> attachedWalk = new();

            internal static ConstructedGraphScratch Rent()
            {
                ConstructedGraphScratch? scratch = free;
                free = null;
                return scratch ?? new ConstructedGraphScratch();
            }

            internal static void Return(ConstructedGraphScratch scratch)
            {
                if (scratch.stagedById.Count > MaxPooledRows
                    || scratch.ownedByPath.Count > MaxPooledRows
                    || scratch.parentByChildId.Count > MaxPooledRows)
                    return;
                scratch.stagedById.Clear();
                scratch.reachableStagedIds.Clear();
                scratch.ownedByPath.Clear();
                scratch.parentByChildId.Clear();
                scratch.pending.Clear();
                scratch.traversal.Clear();
                scratch.attachedRoots.Clear();
                scratch.attachedWalk.Clear();
                free = scratch;
            }
        }

        private static void PrepareConstructedGraph(
            ConstructedGraphScratch scratch,
            NeoClient client,
            MemberValue root,
            List<MemberValue> rows,
            NeoConstructionScope scope,
            bool requireCompleteRoot,
            bool trustedMaterialization,
            RuntimeClassPlan? trustedRootPlan,
            Member? argumentMember = null,
            string? argumentPath = null)
        {
            IReadOnlyDictionary<string, NeoValueOwnership>
                referenceOwnershipByPath = scope.referenceOwnershipByPath;
            if (!string.IsNullOrEmpty(root.mapKey))
            {
                throw new InvalidOperationException(
                    $"Parentless constructed Class root '{root.id}' cannot arrive pre-stamped with partition '{root.mapKey}'.");
            }
            root.mapKey = null;
            Dictionary<string, MemberValue> stagedById = scratch.stagedById;
            foreach (MemberValue row in rows)
            {
                if (string.IsNullOrEmpty(row.id))
                {
                    throw new InvalidOperationException(
                        "Constructed value graph contains a row without an id.");
                }
                if (!stagedById.TryAdd(row.id, row))
                {
                    throw new InvalidOperationException(
                        $"Constructed value graph contains duplicate row id '{row.id}'.");
                }
                if (!trustedMaterialization
                    && client.TryGetValue(row.id, out MemberValue? _))
                {
                    throw new InvalidOperationException(
                        $"Constructed value graph row id '{row.id}' collides with an existing value.");
                }
            }

            HashSet<string> reachableStagedIds = scratch.reachableStagedIds;
            reachableStagedIds.Add(root.id);
            Dictionary<string, string> ownedByPath = scratch.ownedByPath;
            Dictionary<string, string> parentByChildId = scratch.parentByChildId;
            List<PendingConstructorReference> pending = scratch.pending;
            if (argumentMember is not null)
            {
                ValidateConstructedValueLink(client, argumentMember, root.id, null, null,
                    stagedById, reachableStagedIds, ownedByPath, parentByChildId, pending,
                    null, argumentPath!, scratch.traversal, NeoGenericResolution.EmptyEnv,
                    referenceOwnershipByPath);
            }
            else
            {
                ValidateConstructedClassRow(
                    client,
                    (ObjectMemberValue)root,
                    root.classId
                        ?? throw new InvalidOperationException(
                            "Constructed Class root has no runtime classId."),
                    stagedById,
                    reachableStagedIds,
                    ownedByPath,
                    parentByChildId,
                    pending,
                    path: root.classId!,
                    scratch.traversal,
                    referenceOwnershipByPath,
                    requireCompleteRoot,
                    trustedMaterialization,
                    trustedRootPlan);
            }

            if (!trustedMaterialization)
            {
                foreach (string stagedId in stagedById.Keys)
                {
                    if (!reachableStagedIds.Contains(stagedId))
                    {
                        throw new InvalidOperationException(
                            $"Constructed value graph contains orphan staged row '{stagedId}'.");
                    }
                }
            }

            // Preflight every ownership decision before the first import. This
            // keeps an already-owned reference error from leaving earlier
            // imported rows behind.
            foreach (PendingConstructorReference reference in pending)
            {
                NeoValueOwnership ownership;
                if (referenceOwnershipByPath is not null
                    && referenceOwnershipByPath.TryGetValue(
                        reference.path,
                        out NeoValueOwnership suppliedOwnership))
                {
                    ownership = suppliedOwnership;
                    if (!client.TryGetValue(
                            ownership,
                            reference.sourceValueId,
                            out MemberValue? _))
                    {
                        throw new InvalidOperationException(
                            $"Constructed field '{reference.path}' references missing {ownership} value '{reference.sourceValueId}'.");
                    }
                }
                else if (!client.TryGetValueOwnership(
                             reference.sourceValueId,
                             out ownership))
                {
                    throw new InvalidOperationException(
                        $"Constructed field '{reference.path}' references missing value '{reference.sourceValueId}'.");
                }
                reference.sourceOwnership = ownership;
                if (ownership == NeoValueOwnership.Session
                    && client.ExistingValueNode(reference.sourceValueId)?.sharedGetterResult != true
                    && !(scope.ExistingEvaluationContext is { } evaluationContext
                        && evaluationContext.allocationTracker
                            .IsKnownParentlessAllocatedRoot(
                                reference.sourceValueId))
                    && client.TryFindOwnedParent(
                        ownership,
                        reference.sourceValueId,
                        out string? parentValueId,
                        out NeoValueOwnership parentOwnership)
                    && !client.HasSharedGetterAncestor(parentValueId)
                    // P127 §8.1. An unplaced owner shares the value.
                    && client.IsPlacedValue(parentOwnership, parentValueId)
                    && !client.IsReferenceOwnedByReplayingVirtualInstance(
                        ownership,
                        reference.sourceValueId))
                {
                    throw new InvalidOperationException(client.OwnershipError(
                        reference.sourceValueId, parentValueId, client.DeclaredSlotName(reference.member.id)));
                }
            }

            List<(string valueId, Member member)> attachedRoots = scratch.attachedRoots;
            NeoWritePlan? enclosingPlan = client.EnclosingWritePlan;
            // A constructor receiving only fresh roots in their final partition
            // links them in the new graph. There are no earlier rows to edit.
            bool alreadyPlaced = pending.Count == 0 || enclosingPlan is null
                && scope.ExistingEvaluationContext is { } context
                && CanAttachDirectly(client, pending, context.allocationTracker);
            scratch.LocalConstruction = alreadyPlaced;
            NeoWritePlan? adoptionPlan = alreadyPlaced ? null : enclosingPlan ?? new NeoWritePlan(client);
            var checkpoint = adoptionPlan?.Open();
            NeoClient.CandidateReadScope? candidateRead = adoptionPlan is null ? null : client.ReadCandidate(adoptionPlan);
            try
            {
                Dictionary<ObjectMemberValue, Dictionary<string, string>>? keyImports = null;
                foreach (PendingConstructorReference reference in pending)
                {
                    bool isKnownParentlessConstructorRoot = alreadyPlaced
                        || reference.sourceOwnership == NeoValueOwnership.Session
                            && client.HasWritableValue(NeoValueOwnership.Session, reference.sourceValueId)
                            && client.ExistingValueNode(reference.sourceValueId)?.sharedGetterResult != true
                            && scope.ExistingEvaluationContext is { } importContext
                            && importContext.allocationTracker.IsKnownParentlessAllocatedRoot(reference.sourceValueId);
                    InitializedListenerOccurrence? listenerInitializer = null;
                    scope.listenerInitializers?.TryGetValue(reference.path, out listenerInitializer);
                    string importedValueId = isKnownParentlessConstructorRoot
                        ? reference.sourceValueId
                        : reference.sourceOwnership == NeoValueOwnership.Session
                            ? client.ImportValueReference(
                                NeoValueOwnership.Session,
                                reference.sourceValueId,
                                client.IsReferenceOwnedByReplayingVirtualInstance(
                                    NeoValueOwnership.Session,
                                    reference.sourceValueId)
                                        ? reference.sourceValueId
                                        : null,
                                NeoClient.ListenerCopyIntent.ConstructionProjection,
                                listenerInitializer?.ClonedIds)
                            : client.CloneOwnedValueReferenceForNewParent(
                                NeoValueOwnership.Session,
                                reference.sourceOwnership,
                                reference.sourceValueId,
                                reference.member,
                                listenerInitializer?.ClonedIds);
                    if (listenerInitializer is not null)
                        listenerInitializer.ValueId = importedValueId;
                    if (scope.initializerSources?.TryGetValue(reference.path, out string? authoredId) == true
                        && client.TryGetWritableValue(NeoValueOwnership.Session, importedValueId, out MemberValue? initialized))
                        initialized.sourceValueId = authoredId;
                    if (importedValueId != reference.sourceValueId)
                        parentByChildId.Remove(reference.sourceValueId);
                    parentByChildId[importedValueId] = reference.parentValueId;
                    attachedRoots.Add((importedValueId, reference.member));
                    if (reference.keyParent is { } dictionary)
                    {
                        if (importedValueId != reference.sourceValueId)
                        {
                            keyImports ??= new();
                            if (!keyImports.TryGetValue(dictionary, out var replacements))
                                keyImports.Add(dictionary, replacements = new(StringComparer.Ordinal));
                            replacements.Add(reference.sourceValueId, importedValueId);
                        }
                    }
                    else
                        reference.replaceValueId!(importedValueId);
                    bool retainsValidatedConstructionStamp = alreadyPlaced
                        || isKnownParentlessConstructorRoot
                        && scope.ExistingEvaluationContext is { } stampContext
                        && client.TryGetValue(
                            NeoValueOwnership.Session,
                            importedValueId,
                            out MemberValue? importedRow)
                        && stampContext.allocationTracker
                            .IsKnownNormalizedParentlessGraph(
                                reference.sourceValueId,
                                importedRow!,
                                reference.expectedMapKey,
                                reference.expectedContainerId);
                    if (!retainsValidatedConstructionStamp)
                    {
                        client.RestampAdoptedGraph(
                            adoptionPlan!, NeoValueOwnership.Session,
                            importedValueId,
                            reference.member,
                            reference.expectedMapKey,
                            reference.expectedContainerId);
                    }
                }
                // Rebuild once after importing both halves, preserving insertion order
                // even when every class key was copied from another store.
                if (keyImports is not null)
                {
                    foreach (var import in keyImports)
                    {
                        var pairs = import.Key.value!;
                        var remapped = new Dictionary<string, string>(pairs.Count, StringComparer.Ordinal);
                        foreach (var pair in pairs)
                            remapped.Add(import.Value.TryGetValue(pair.Key, out string? key) ? key : pair.Key, pair.Value);
                        import.Key.value = remapped;
                    }
                }
                BindConstructedDelegateTargets(client, attachedRoots, stagedById, parentByChildId, scratch.attachedWalk);
                // A normalized, non-generic root keeps its type environment
                // when attached to a plain field on another such root.
                if (scratch.LocalConstruction)
                    foreach (var reference in pending)
                        if (reference.parentValueId != root.id
                            || reference.member is not ClassMember { TypeArguments: null }
                            || !stagedById.TryGetValue(reference.sourceValueId, out var child)
                            || child is not ObjectMemberValue
                            {
                                classId: string childClass, typeSource: null,
                                genericBindings: null, valueType: null
                            }
                            || client.ResolveClassNode(childClass).DeclaresParam)
                        {
                            scratch.LocalConstruction = false;
                            break;
                        }
                scope.initializerSources?.Clear();
                if (scope.listenerInitializers is { Count: > 0 } initializers)
                {
                    foreach (var occurrence in initializers.Values)
                        client.CaptureAuthoredListenerDefaults(
                            occurrence.Source.changeListeners, occurrence.Source.changeListenerEndpoints,
                            occurrence.ClonedIds, occurrence.Member,
                            new ObjectMemberValue { id = occurrence.ValueId },
                            (occurrence.Source as MemberValue)?.id, resolveImmediately: false, preserveProductListeners: true);
                    initializers.Clear();
                }
                if (scope.ExistingEvaluationContext is { } evaluationContext)
                {
                    scratch.parentByChildId = evaluationContext.allocationTracker
                        .RegisterConstructedParents(parentByChildId);
                }
            }
            catch
            {
                if (checkpoint is { } before)
                    adoptionPlan!.Rollback(before);
                throw;
            }
            finally
            {
                candidateRead?.Dispose();
            }
            if (adoptionPlan is not null)
            {
                adoptionPlan.Close();
                if (enclosingPlan is null)
                    adoptionPlan.Commit();
            }
        }

        // A plain initializer that only passes locals to stored fields can
        // build those fields in the constructor's own graph. Any user code
        // that could observe the intermediate object keeps assignment order.
        internal static FunctionPointer? ConstructorForInitializer(ObjectInitializerPointer site,
            NeoScript.NeoScriptScope scope, NeoScript.NSGetterEvaluator.Context context)
        {
            NeoClient client = context.client;
            if (!TryGetResolvedSite(client, site, ref site.resolvedSite, out InitializerSite binding))
            {
                var constructor = BindInitializer(client, site, out var child);
                binding = new InitializerSite(constructor, child);
                CacheResolvedSite(client, site, ref site.resolvedSite, binding);
            }
            if (binding.Constructor is null || binding.Child is null)
                return binding.Constructor;
            // Assignment of an existing class may copy or retain an alias.
            // Only adopt an unplaced value made in this invocation.
            if (!scope.TryReadSlotValue(binding.Child, out object? value))
                return null;
            if (value is NeoScript.NeoScriptObject { flatClone: not null, owner: null } clone
                && clone.client == client && clone.IsPrivateTo(context.allocationTracker))
                return binding.Constructor;
            return NeoScript.NSGetterEvaluator.FindRowReference(value, context, observe: false)
                    is { ownership: NeoValueOwnership.Session } reference
                && context.allocationTracker.IsKnownParentlessAllocatedRoot(reference.valueId)
                ? binding.Constructor : null;
        }

        internal static object? InitializeSimple(FunctionPointer initializer, NeoScript.NeoScriptScope scope, NeoScript.NSGetterEvaluator.Context ctx)
        {
            var info = ((ClassConstructorFunction)initializer.function).info;
            var buffers = info.buffers;
            if (buffers != null && !ctx.client.HoldsScriptAliases
                && TryGetResolvedSite<object>(ctx.client, info, ref info.resolvedSite, out var known)
                && known is RuntimeConstructorMetadata { replayStoredInstance: false, frameLabel: not null } metadata
                && metadata.DetachedPlan(ctx.client, info.schemaClassInfo.classId) is { requiresConstructor: false, hasInitializers: false } plan
                && buffers.TryRent())
            {
                try
                {
                    var fields = buffers.Fields(info.fields);
                    for (int i = 0; i < fields.Length; i++)
                    {
                        var variable = (VariablePointer)info.fields[i].valuePointer;
                        if (!scope.TryReadSlotValue(variable, out var value) || value is not (null or double or bool or NeoScript.NeoScriptObject { attachedId: null }))
                            return NeoScript.NSGetterEvaluator.EvalPointer(initializer, scope, ctx);
                        fields[i].value = value;
                    }
                    int frame = EnterConstructionFrame(ctx, metadata.frameLabel, ref metadata.constructionFrames);
                    try
                    {
                        if (CreateDetached(plan, fields, ctx) is { } created)
                            return created;
                    }
                    finally
                    {
                        ctx.ExitFunction(frame);
                    }
                }
                finally
                {
                    buffers.Return();
                }
            }
            return NeoScript.NSGetterEvaluator.EvalPointer(initializer, scope, ctx);
        }

        private sealed class InitializerSite
        {
            internal readonly FunctionPointer? Constructor;
            internal readonly VariablePointer? Child;

            internal InitializerSite(FunctionPointer? constructor, VariablePointer? child)
            {
                Constructor = constructor;
                Child = child;
            }
        }

        private static FunctionPointer? BindInitializer(NeoClient client, ObjectInitializerPointer site, out VariablePointer? child)
        {
            child = null;
            if (site.receiver.pointer is not FunctionPointer { function: ClassConstructorFunction constructor }
                || constructor.info.fields.Length != 0 || site.assignments.Length == 0
                || constructor.info.schemaClassInfo.typeArguments is { Count: > 0 })
                return null;
            var type = constructor.info.schemaClassInfo;
            if (!client.TryGetClass(type.classId, out _) || HasImplicitBaseConstructor(client, type.classId)
                || client.ResolveClassNode(type.classId).Tracked)
                return null;
            var plan = ResolveRuntimeClassPlan(client, type.classId);
            if (plan.genericEnv.Count != 0)
                return null;
            foreach (var (_, member) in plan.stored)
                if (InitializerOf(member) is not null
                    || HasExplicitDefaultValue(member) && DefaultGraphHasInitializer(client, member))
                    return null;

            var fields = new FunctionClassConstructorField[site.assignments.Length];
            var assigned = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < fields.Length; index++)
            {
                var assignment = site.assignments[index];
                if (assignment.operatorValue != "=" || assignment.bindings is not { Length: 1 } bindings
                    || bindings[0].pointer is not VariablePointer receiver || receiver.variableId != site.receiver.id
                    || assignment.pointer is not VariablePointer local || local.variableId == receiver.variableId
                    || local.variableId == bindings[0].id
                    || assignment.target.pointer is not KeyOfPointer { memberId: string id } target
                    || target.optional == true || target.keyOf.pointer is not VariablePointer owner
                    || owner.variableId != bindings[0].id || target.keyOf.key is not ValuePointer key
                    || key.value?.value?.Type != JTokenType.String)
                    return null;
                string name = key.value.value.ToString();
                if (!assigned.Add(name) || !plan.membersBySchemaKey.TryGetValue(name, out var member)
                    || member.id != id || !IsStoredConstructorMember(member)
                    || FixednessOf(member, Fixedness.Writable) != Fixedness.Writable
                    || client.ChildOwnership(member, NeoValueOwnership.Session) != NeoValueOwnership.Session
                    || member is not (BoolMember or IntMember or FloatMember or SpriteMember or ClassMember)
                    || member is ClassMember && MemberValueFactory.DefaultOf(member) is IMemberValueBase<Dictionary<string, string>?> { value: not null })
                    return null;
                if (member is ClassMember)
                {
                    if (child is not null)
                        return null;
                    child = local;
                }
                fields[index] = new FunctionClassConstructorField
                {
                    schemaKey = name,
                    memberId = id,
                    valuePointer = local,
                };
            }
            return new FunctionPointer
            {
                type = PointerKind.Function,
                function = new ClassConstructorFunction
                {
                    type = FunctionKind.ClassConstructor,
                    info = new FunctionClassConstructorInfo { schemaClassInfo = type, fields = fields },
                },
            };
        }

        private static bool CanAttachDirectly(NeoClient client, List<PendingConstructorReference> pending,
            NeoScript.NeoScriptAllocationTracker allocations)
        {
            foreach (var reference in pending)
            {
                if (reference.sourceOwnership != NeoValueOwnership.Session
                    || client.ExistingValueNode(reference.sourceValueId)?.sharedGetterResult == true
                    || !client.TryGetWritableValue(NeoValueOwnership.Session, reference.sourceValueId, out MemberValue? row)
                    || !allocations.IsKnownNormalizedParentlessGraph(reference.sourceValueId, row,
                        reference.expectedMapKey, reference.expectedContainerId))
                    return false;
            }
            return true;
        }

        private static void BindConstructedDelegateTargets(
            NeoClient client,
            List<(string valueId, Member member)> attachedRoots,
            Dictionary<string, MemberValue> stagedById,
            Dictionary<string, string> parentByChildId,
            Stack<(string valueId, Member? member)> pending)
        {
            // Initializers may construct a track separately before attaching it.
            // Include those already-published owned rows in the enclosing graph.
            foreach (var root in attachedRoots)
                pending.Push(root);
            while (pending.Count > 0)
            {
                var next = pending.Pop();
                if (stagedById.ContainsKey(next.valueId)
                    || !client.TryGetValue(NeoValueOwnership.Session, next.valueId, out MemberValue? attached))
                    continue;
                stagedById.Add(next.valueId, attached);
                foreach (var child in client.EnumerateOwnedChildLinks(attached, next.member))
                {
                    parentByChildId[child.valueId] = attached.id;
                    pending.Push(child);
                }
            }
            foreach (MemberValue row in stagedById.Values)
            {
                if (row is not DelegateMemberValue { value: { IsMemberTarget: true, valueId: null } target }
                    || !client.TryGetMember(target.memberId!, out Member? method)
                    || method.Modifier == NeoMemberModifierKind.Static
                    || NeoExtensionRuntime.Descriptor(method) is not null)
                    continue;

                // Declaration defaults contain unbound method groups. The validated
                // ownership graph gives each row one parent; choose its nearest
                // enclosing instance that owns the method, matching web construction.
                string current = row.id;
                while (parentByChildId.TryGetValue(current, out string? parentId))
                {
                    current = parentId;
                    if (!stagedById.TryGetValue(parentId, out MemberValue? parent)
                        || parent is not ObjectMemberValue { classId: { } classId })
                        continue;
                    bool bound = false;
                    foreach (NeoSchemaClass owner in client.ResolveClassInheritanceChain(classId))
                    {
                        if (!owner.schema.ContainsValue(target.memberId!))
                            continue;
                        target.valueId = parentId;
                        bound = true;
                        break;
                    }
                    if (bound)
                        break;
                }
            }
        }

        private static void ValidateConstructedClassRow(
            NeoClient client,
            ObjectMemberValue row,
            string classId,
            IReadOnlyDictionary<string, MemberValue> stagedById,
            HashSet<string> reachableStagedIds,
            Dictionary<string, string> ownedByPath,
            Dictionary<string, string> parentByChildId,
            List<PendingConstructorReference> pending,
            string path,
            HashSet<string> traversal,
            IReadOnlyDictionary<string, NeoValueOwnership>?
                referenceOwnershipByPath,
            bool requireRequiredMembers = true,
            bool trustedMaterialization = false,
            RuntimeClassPlan? knownClassPlan = null, bool partial = false)
        {
            if (!traversal.Add(row.id))
            {
                throw new InvalidOperationException(
                    $"Constructed value graph contains an owned cycle at '{path}'/'{row.id}'.");
            }
            try
            {
                if (!trustedMaterialization
                    && !IsAssignableNeoSchemaClass(client, classId, classId))
                {
                    throw new InvalidOperationException(
                    $"Constructed Class row '{row.id}' has unknown runtime class '{classId}'.");
                }
                if (row.value is null)
                {
                    throw new InvalidOperationException(
                        $"Constructed Class root '{path}' cannot have a null record payload.");
                }
                RuntimeClassPlan classPlan = knownClassPlan
                    ?? ResolveRuntimeClassPlan(client, classId);
                IList<MergedSchemaEntry> schema = classPlan.schema;
                Dictionary<string, MergedSchemaEntry> schemaByKey =
                    classPlan.schemaByKey;
                if (!trustedMaterialization)
                {
                    foreach (string key in row.value.Keys)
                    {
                        if (!schemaByKey.ContainsKey(key))
                        {
                            throw new InvalidOperationException(
                                $"Constructed Class row '{path}' contains unknown schema key '{key}'.");
                        }
                    }
                }

                IReadOnlyDictionary<string, NeoGenericEnvEntry> env =
                    classPlan.genericEnv;
                if (trustedMaterialization)
                {
                    foreach (var field in row.value!)
                        VisitChild(classPlan.membersBySchemaKey[field.Key], field.Key, field.Value);
                    return;
                }
                // Indexed: an interface foreach would box its enumerator per row.
                for (int entryIndex = 0; entryIndex < schema.Count; entryIndex++)
                {
                    MergedSchemaEntry entry = schema[entryIndex];
                    Member member =
                        classPlan.membersBySchemaKey[entry.schemaKey];
                    if (!IsStoredConstructorMember(member))
                    {
                        if (!trustedMaterialization
                            && row.value.ContainsKey(entry.schemaKey))
                        {
                            throw new InvalidOperationException(
                                $"Constructed Class row '{path}' contains non-stored member '{entry.schemaKey}'.");
                        }
                        continue;
                    }
                    if (!row.value.TryGetValue(entry.schemaKey, out string? childId))
                    {
                        // P43 §6.1: a declared constructor's body (step 3) and
                        // its call site's initializer block (step 4) both run
                        // AFTER this graph is prepared, so the root is
                        // legitimately incomplete here. Completeness and non-nullness
                        // are checked on the finished instance instead — see
                        // AssertDeclaredConstructorRootIsComplete. Nested rows
                        // always keep the check; nothing writes into them
                        // between preparation and publication.
                        // Sparse replay gets omitted members from its stored
                        // overlay, and a constant reads its shared value.
                        if (member.Requirement == NeoMemberRequirementKind.Required
                            && requireRequiredMembers && !partial
                            && !client.IsReplayingVirtualInstance
                            && !(member.Storage == NeoMemberStorage.Immutable && HasExplicitDefaultValue(member))
                            && !IsConstantMember(client, member))
                        {
                            throw new InvalidOperationException(
                                $"Constructed Class row '{path}' is missing required member '{entry.schemaKey}'/'{entry.memberId}'.");
                        }
                        continue;
                    }
                    if (!trustedMaterialization
                        && string.IsNullOrEmpty(childId))
                    {
                        throw new InvalidOperationException(
                            $"Constructed Class row '{path}.{entry.schemaKey}' references an empty value id.");
                    }
                    VisitChild(member, entry.schemaKey, childId);

                }
                void VisitChild(Member member, string key, string childId)
                {
                    bool childIsTrustedStaged = trustedMaterialization
                        && stagedById.ContainsKey(childId);
                    ValidateConstructedValueLink(
                        client,
                        member,
                        childId,
                        childIsTrustedStaged
                            ? null
                            : ReplaceFieldValueId(row, key),
                        row.mapKey,
                        stagedById,
                        reachableStagedIds,
                        ownedByPath,
                        parentByChildId,
                        pending,
                        row.id,
                        childIsTrustedStaged
                            && referenceOwnershipByPath is { Count: 0 }
                            ? path
                            : $"{path}.{key}",
                        traversal,
                        member.ownerEnvironment ?? env,
                        referenceOwnershipByPath,
                        trustedMaterialization,
                        requireNonNull: requireRequiredMembers, partial: partial);
                }

            }
            finally
            {
                traversal.Remove(row.id);
            }
        }

        private static void ValidateConstructedValueLink(
            NeoClient client,
            Member member,
            string valueId,
            Action<string>? replaceValueId,
            string? parentMapKey,
            IReadOnlyDictionary<string, MemberValue> stagedById,
            HashSet<string> reachableStagedIds,
            Dictionary<string, string> ownedByPath,
            Dictionary<string, string> parentByChildId,
            List<PendingConstructorReference> pending,
            string? parentValueId,
            string path,
            HashSet<string> traversal,
            IReadOnlyDictionary<string, NeoGenericEnvEntry> env,
            IReadOnlyDictionary<string, NeoValueOwnership>?
                referenceOwnershipByPath,
            bool trustedMaterialization = false,
            string? expectedContainerId = null,
            bool requireNonNull = true,
            ObjectMemberValue? keyParent = null, bool partial = false)
        {
            bool isStaged = stagedById.TryGetValue(
                valueId,
                out MemberValue? row);
            bool sharedBox = member is ObjectMember && row?.valueType is not null;
            if ((sharedBox || !trustedMaterialization || !isStaged)
                && ownedByPath.TryGetValue(valueId, out string? priorPath))
            {
                // Repeated object references borrow one box; its payload has one owner.
                // Validate each slot, but walk the shared payload only once.
                if (sharedBox)
                {
                    ValidateConstructedRowShape(client, member, row!, path, requireNonNull, env);
                    if (!MapKeyCanMoveTo(row!.mapKey, client.ResolveCreatedValueMapKey(member, parentMapKey, parentValueId)))
                        throw new InvalidOperationException($"Constructed box '{valueId}' cannot be shared across partitions.");
                    return;
                }
                throw new InvalidOperationException(
                    $"Constructed value '{valueId}' would have two owned parents ('{priorPath}' and '{path}'). Call Clone() explicitly for a second owner.");
            }
            if (sharedBox || !trustedMaterialization || !isStaged)
            {
                ownedByPath[valueId] = path;
            }
            if (parentValueId is not null)
                parentByChildId[valueId] = parentValueId;
            string? expectedMapKey = client.ResolveCreatedValueMapKey(
                member,
                parentMapKey,
                parentValueId);

            if (row is null)
            {
                // An object slot holds an existing class value as a class field does.
                if (member is not (ClassMember or ListMember or DictionaryMember or ObjectMember))
                {
                    throw new InvalidOperationException(
                        $"Constructed field '{path}' references unstaged value '{valueId}' for non-aggregate member '{member.id}'.");
                }
                bool sourceExists = referenceOwnershipByPath is not null
                    && referenceOwnershipByPath.TryGetValue(
                        path,
                        out NeoValueOwnership suppliedOwnership)
                        ? client.TryGetValue(
                            suppliedOwnership,
                            valueId,
                            out MemberValue? source)
                        : client.TryGetValue(
                            valueId,
                            out source);
                if (!sourceExists)
                {
                    throw new InvalidOperationException(
                        $"Constructed field '{path}' references missing aggregate value '{valueId}'.");
                }
                ValidateConstructedRowShape(client, member, source!, path, requireNonNull, env,
                    trustedReplay: trustedMaterialization && client.IsReplayingVirtualInstance && !NeoClient.VerifiesReplayShortcuts);
                pending.Add(new PendingConstructorReference
                {
                    sourceValueId = valueId,
                    member = member,
                    path = path,
                    expectedMapKey = expectedMapKey,
                    expectedContainerId = expectedContainerId,
                    parentValueId = parentValueId
                        ?? throw new InvalidOperationException(
                            $"Constructed external Class field '{path}' has no parent."),
                    keyParent = keyParent,
                    replaceValueId = keyParent is not null ? null : replaceValueId
                        ?? throw new InvalidOperationException(
                            $"Constructed external Class field '{path}' has no replacement target."),
                });
                return;
            }

            if (!trustedMaterialization)
            {
                reachableStagedIds.Add(valueId);
            }
            if (!trustedMaterialization
                && !MapKeyCanMoveTo(row.mapKey, expectedMapKey))
            {
                throw new InvalidOperationException(
                    $"Constructed field '{path}' carries partition '{row.mapKey ?? "main"}' but resolves to '{expectedMapKey ?? "main"}'.");
            }
            row.mapKey = expectedMapKey;
            if (expectedContainerId is not null)
            {
                if (!trustedMaterialization
                    && !string.IsNullOrEmpty(row.containerId)
                    && row.containerId != expectedContainerId)
                {
                    throw new InvalidOperationException(
                        $"Constructed field '{path}' already belongs to unordered list '{row.containerId}', expected '{expectedContainerId}'.");
                }
                row.containerId = expectedContainerId;
            }
            if (partial && row is PartialLeafMemberValue { value: { } fields } && NeoAnimationLeafFields.KindOf(member) != NeoAnimationLeafKind.None)
            {
                NeoAnimationLeafFields.Compile(NeoAnimationLeafFields.KindOf(member), fields, path);
                return;
            }
            if (!trustedMaterialization)
            {
                ValidateConstructedRowShape(client, member, row, path, requireNonNull, env);
            }
            else if (requireNonNull && RefusesNullRow(client, member, row))
            {
                throw new InvalidOperationException($"Constructed required field '{path}' has a null value.");
            }

            // A box's payload is walked as a field of its held type (P127 §1.3).
            if (member is ObjectMember or ClassMember { DeclaredInterfaceId: not null } && row.valueType is TypeBinding boxed && client.TypeRules.Box(boxed).Member is Member held)
                member = held;
            if (member is SetMember or DictionaryMember && NeoClient.OwnedComparerValueId(row) is string comparerId)
            {
                if (!stagedById.TryGetValue(comparerId, out MemberValue? comparerRow))
                    client.TryGetValue(comparerId, out comparerRow);
                if (comparerRow is not ObjectMemberValue { classId: { } comparerClass })
                    throw new InvalidOperationException($"Constructed field '{path}.Comparer' requires an authored comparer class row.");
                var comparerMember = UnplacedClassMember(client, comparerClass, null, comparerRow);
                var owner = row;
                ValidateConstructedValueLink(client, comparerMember, comparerId,
                    replacement => owner.comparer!.valueId = replacement, row.mapKey,
                    stagedById, reachableStagedIds, ownedByPath, parentByChildId, pending,
                    row.id, $"{path}.Comparer", traversal, env, referenceOwnershipByPath, trustedMaterialization);
            }
            switch (member)
            {
                case ClassMember classMember
                    when row is ObjectMemberValue classRow
                    && classRow.value is not null:
                    {
                        // ValidateConstructedRowShape judged the class.
                        string actualClassId = classMember.RowClassId(classRow.classId);
                        classRow.classId = actualClassId;
                        IReadOnlyDictionary<string, TypeBinding>? classArguments =
                            client.SlotClassArguments(classMember, actualClassId, classRow.genericBindings);
                        // A slot whose arguments name its owner's params
                        // (Box<List<T>> in a Hold<T>) reads them in the
                        // owner's environment, as the owned-member walk does.
                        ValidateConstructedClassRow(
                            client,
                            classRow,
                            actualClassId,
                            stagedById,
                            reachableStagedIds,
                            ownedByPath,
                            parentByChildId,
                            pending,
                            path,
                            traversal,
                            referenceOwnershipByPath,
                            trustedMaterialization: trustedMaterialization,
                            partial: partial || classMember.Payload == NeoMemberPayloadKind.Partial,
                            knownClassPlan: ResolveSlotClassPlan(
                                client,
                                classMember,
                                actualClassId,
                                env,
                                classRow.genericBindings,
                                classArguments));
                        break;
                    }
                case TupleMember tupleMember
                    when row is ArrayMemberValue tupleRow
                    && tupleRow.value is not null:
                    {
                        if (tupleRow.value.Length != tupleMember.elementMemberIds.Length)
                            throw new InvalidOperationException($"Constructed Tuple field '{path}' has the wrong arity.");
                        if (!traversal.Add(tupleRow.id))
                            throw new InvalidOperationException($"Constructed Tuple field '{path}' contains an ownership cycle.");
                        try
                        {
                            var elementEnv = NeoGenericResolution.RowEnvOr(client, tupleRow, tupleMember, env);
                            bool initialized = InitializerOf(tupleMember) is not null;
                            for (int index = 0; index < tupleRow.value.Length; index++)
                            {
                                if (!client.TryGetMember(tupleMember.elementMemberIds[index], out Member? element))
                                    throw new InvalidOperationException($"Constructed Tuple field '{path}' is missing element {index + 1}.");
                                bool holdsDefault = initialized && HoldsTypeArgumentDefault(client, tupleMember, element);
                                element = NeoGenericResolution.SubstituteMember(client, element, elementEnv);
                                string childId = tupleRow.value[index];
                                bool childIsTrustedStaged = trustedMaterialization && stagedById.ContainsKey(childId);
                                ValidateConstructedValueLink(
                                    client,
                                    element,
                                    childId,
                                    childIsTrustedStaged ? null : ReplaceEntryValueId(tupleRow, index),
                                    tupleRow.mapKey,
                                    stagedById,
                                    reachableStagedIds,
                                    ownedByPath,
                                    parentByChildId,
                                    pending,
                                    tupleRow.id,
                                    childIsTrustedStaged && referenceOwnershipByPath is { Count: 0 }
                                        ? path
                                        : $"{path}.Item{index + 1}",
                                    traversal,
                                    elementEnv,
                                    referenceOwnershipByPath,
                                    trustedMaterialization,
                                    requireNonNull: !holdsDefault);
                            }
                        }
                        finally
                        {
                            traversal.Remove(tupleRow.id);
                        }
                        break;
                    }
                case ListMember listMember
                    when row is ArrayMemberValue listRow
                    && listRow.value is not null:
                    {
                        if (!client.TryGetMember(
                                listMember.entryMemberId,
                                out Member? entryMember))
                        {
                            throw new InvalidOperationException(
                                $"Constructed List field '{path}' references missing entry member '{listMember.entryMemberId}'.");
                        }
                        entryMember = NeoGenericResolution.SubstituteMember(
                            client,
                            entryMember,
                            env);
                        bool isUnordered = client.IsUnorderedList(listMember);
                        // Pending imports replace entries only after validation.
                        // An ordered list can therefore read its array in place.
                        var memberIds = isUnordered ? new List<string>(listRow.value) : null;
                        if (memberIds is not null)
                        {
                            // A low-level generated constructor may already carry
                            // canonical unordered membership on staged rows. The
                            // shared runtime materializer temporarily carries ids
                            // inline so external Class references can participate
                            // in the same ownership validation before publication.
                            foreach (MemberValue stagedRow in stagedById.Values)
                            {
                                if (stagedRow.containerId == listRow.id
                                    && !memberIds.Contains(stagedRow.id))
                                {
                                    memberIds.Add(stagedRow.id);
                                }
                            }
                        }
                        int count = memberIds?.Count ?? listRow.value.Length;
                        for (int index = 0; index < count; index++)
                        {
                            string childId = memberIds is null ? listRow.value[index] : memberIds[index];
                            bool childIsTrustedStaged = trustedMaterialization
                                && stagedById.ContainsKey(childId);
                            ValidateConstructedValueLink(
                                client,
                                entryMember,
                                childId,
                                childIsTrustedStaged
                                    ? null
                                    : isUnordered
                                    ? _ => { }
                            : ReplaceEntryValueId(listRow, index),
                                listRow.mapKey,
                                stagedById,
                                reachableStagedIds,
                                ownedByPath,
                                parentByChildId,
                                pending,
                                listRow.id,
                                childIsTrustedStaged
                                    && referenceOwnershipByPath is { Count: 0 }
                                    ? path
                                    : $"{path}[{index}]",
                                traversal,
                                env,
                                referenceOwnershipByPath,
                                trustedMaterialization,
                                expectedContainerId: isUnordered
                                    ? listRow.id
                                    : null);
                        }
                        if (memberIds is not null)
                        {
                            // Unordered List payload is only the present/null
                            // discriminator; membership lives on entry rows.
                            client.RememberReplayEntryOrder(memberIds);
                            listRow.value = Array.Empty<string>();
                        }
                        break;
                    }
                case DictionaryMember dictionaryMember
                    when row is ObjectMemberValue dictionaryRow
                    && dictionaryRow.value is not null:
                    {
                        if (!client.TryGetMember(
                                dictionaryMember.entryMemberId,
                                out Member? entryMember))
                        {
                            throw new InvalidOperationException(
                                $"Constructed Dictionary field '{path}' references missing entry member '{dictionaryMember.entryMemberId}'.");
                        }
                        entryMember = NeoGenericResolution.SubstituteMember(
                            client,
                            entryMember,
                            env);
                        Member? keyMember = DictionaryKeyMember(client, dictionaryMember, env);
                        int index = 0;
                        foreach (var pair in dictionaryRow.value)
                        {
                            string key = pair.Key;
                            bool childIsTrustedStaged = trustedMaterialization
                                && stagedById.ContainsKey(pair.Value);
                            ValidateConstructedValueLink(
                                client,
                                entryMember,
                                pair.Value,
                                childIsTrustedStaged
                                    ? null
                                    : ReplaceFieldValueId(dictionaryRow, key),
                                dictionaryRow.mapKey,
                                stagedById,
                                reachableStagedIds,
                                ownedByPath,
                                parentByChildId,
                                pending,
                                dictionaryRow.id,
                                childIsTrustedStaged
                                    && referenceOwnershipByPath is { Count: 0 }
                                    ? path
                                    : $"{path}[{key}]",
                                traversal,
                                env,
                                referenceOwnershipByPath,
                                trustedMaterialization);
                            if (keyMember is not null)
                            {
                                ValidateConstructedValueLink(client, keyMember, key, null,
                                    dictionaryRow.mapKey, stagedById, reachableStagedIds, ownedByPath,
                                    parentByChildId, pending, dictionaryRow.id, $"{path}.Keys[{index}]", traversal, env,
                                    referenceOwnershipByPath, trustedMaterialization, keyParent: dictionaryRow);
                            }
                            index++;
                        }
                        break;
                    }
            }
        }

        // Built only for a link that may be replaced: a captured loop variable
        // would allocate its closure on every iteration, trusted or not.
        private static Action<string> ReplaceFieldValueId(ObjectMemberValue row, string key) =>
            replacement => row.value![key] = replacement;

        private static Action<string> ReplaceEntryValueId(ArrayMemberValue row, int index) =>
            replacement => row.value![index] = replacement;

        /// <summary>The name of class <paramref name="classId"/>, or its id when it's missing.</summary>
        private static string ClassName(NeoClient client, string classId) =>
            client.TryGetClass(classId, out NeoSchemaClass? schemaClass) ? schemaClass.name : classId;

        /// <param name="env">The environment <paramref name="member"/> was read in.</param>
        private static void ValidateConstructedRowShape(
            NeoClient client,
            Member member,
            MemberValue row,
            string path,
            bool requireNonNull,
            IReadOnlyDictionary<string, NeoGenericEnvEntry> env,
            bool trustedReplay = false)
        {
            if (member is ClassMember comparerSlot && row is PayloadMemberValue { value: { } comparerPayload }
                && row.valueType is { } comparerType && client.TypeRules.Box(comparerType).Kind == NeoBoxFormKind.Comparer)
            {
                NeoStorablePayloads.ValidateBuiltInComparer(comparerPayload, path);
                var expected = NeoTypeBindings.FromTypeInfo(NeoNSFunctionRuntime.TypeInfoFromBindingMember(client, comparerSlot, env, new HashSet<string>()));
                if (!ComparerType(client, path, comparerPayload).Equals(comparerType)
                    || !NeoInterfaceDispatch.Of(client).Converts(comparerType, expected))
                    throw new InvalidOperationException($"Constructed comparer field '{path}' has an incompatible held type.");
                return;
            }
            if (member is ClassMember { DeclaredInterfaceId: not null } && row.valueType is { } boxedType)
            {
                var expected = NeoTypeBindings.FromTypeInfo(NeoNSFunctionRuntime.TypeInfoFromBindingMember(client, member, env, new HashSet<string>()));
                var form = client.TypeRules.Box(boxedType);
                if (form.Member is null || !NeoInterfaceDispatch.Of(client).Converts(boxedType, expected))
                    throw new InvalidOperationException($"Constructed interface field '{path}' has an incompatible held type.");
                ValidateConstructedRowShape(client, form.Member, row, path, requireNonNull, env);
                return;
            }
            bool shapeMatches = member switch
            {
                NullMember => row is NullMemberValue,
                BoolMember => row is BoolMemberValue,
                IntMember => row is NumberMemberValue number
                    && (number.value is null
                        || NeoNumbers.IsWhole(number.value.Value)),
                FloatMember => row is NumberMemberValue,
                StringMember or DecimalMember => row is StringMemberValue,
                DictionaryMember or ClassMember => row is ObjectMemberValue,
                ListMember or TupleMember or EnumMember or LookupMember or DialogueLookupMember =>
                    row is ArrayMemberValue,
                SpriteMember => row is SpriteMemberValue,
                AudioMember => row is FileMemberValue,
                Vector2Member or Vector2IntMember => row is Vector2MemberValue,
                Vector3Member or Vector3IntMember => row is Vector3MemberValue,
                ColorMember => row is ColorMemberValue,
                VariantMember => row is VariantMemberValue,
                DelegateMember => row is DelegateMemberValue,
                ActionMember => row is ActionMemberValue,
                // A box stores as its held type's member, and a Type,
                // CultureInfo or NumberFormatInfo slot as its payload (P127 §1.3).
                ObjectMember => row.valueType is not null
                    || row is ObjectMemberValue or NullMemberValue or PayloadMemberValue,
                _ => false,
            };
            if (!shapeMatches)
            {
                throw new InvalidOperationException(
                    $"Constructed field '{path}' has row shape '{NeoDiagnostic.NameOf(row)}', incompatible with schema member '{member.id}' ({member.kind}).");
            }
            if (requireNonNull && RefusesNullRow(client, member, row))
            {
                throw new InvalidOperationException(
                    $"Constructed required field '{path}' has a null value.");
            }
            if (member is DecimalMember
                && row is StringMemberValue decimalRow
                && decimalRow.value is not null
                && NeoDecimalValues.GetViolation(decimalRow.value)
                    != NeoDecimalValues.Violation.None)
            {
                throw new InvalidOperationException(
                    $"Constructed Decimal field '{path}' is not a canonical decimal value.");
            }
            if (member is ClassMember classMember
                && row is ObjectMemberValue classRow)
            {
                string actualClassId = classMember.RowClassId(classRow.classId);
                if (!client.SlotNamesClass(classMember, actualClassId))
                {
                    throw new InvalidOperationException(
                        $"Constructed Class field '{path}' has incompatible runtime class '{actualClassId}'.");
                }
                // A compiled initializer already checked its constructed
                // arguments. Keep the runtime class and null checks above.
                if (!trustedReplay && classRow.value is not null
                    && classMember.DeclaredInterfaceId is null
                    && classMember.classArguments is { Count: > 0 })
                {
                    NeoSlotAdmission admission = NeoGenericResolution.ConstructedSlotAccepts(client, classMember, actualClassId, env);
                    if (!admission.ok)
                    {
                        throw new InvalidOperationException(
                            $"Constructed Class field '{path}' rejects class \"{ClassName(client, actualClassId)}\": {admission.reason}.");
                    }
                }
            }
        }

        internal static bool IsNullStoredValue(MemberValue row)
        {
            return row switch
            {
                NullMemberValue => true,
                BoolMemberValue value => value.value is null,
                NumberMemberValue value => value.value is null,
                StringMemberValue value => value.value is null,
                ArrayMemberValue value => value.value is null,
                ObjectMemberValue value => !value.HasPayload,
                PayloadMemberValue value => value.value is null,
                SpriteMemberValue value => value.value is null,
                FileMemberValue value => value.value is null,
                Vector2MemberValue value => value.value is null,
                Vector3MemberValue value => value.value is null,
                ColorMemberValue value => value.value is null,
                DelegateMemberValue value => value.value is null,
                ActionMemberValue value => value.value is null,
                VariantMemberValue value => value.value is null,
                PartialLeafMemberValue value => value.value is null,
                _ => true,
            };
        }

        private static bool IsAssignableNeoSchemaClass(
            NeoClient client,
            string actualClassId,
            string expectedClassId)
        {
            if (!client.TryGetClass(actualClassId, out NeoSchemaClass? _))
                return false;
            return client.ClassChainContains(actualClassId, expectedClassId);
        }

        private static bool MapKeyCanMoveTo(
            string? currentMapKey,
            string? expectedMapKey)
        {
            return string.IsNullOrEmpty(currentMapKey)
                || currentMapKey == expectedMapKey;
        }


        /// <summary>
        /// Materializes the shared NeoScript <c>classConstructor</c>
        /// intrinsic through the same Session-backed value graph used by
        /// generated public C# constructors. Explicit fields are applied by
        /// schema/member id; ordinary required defaults are then filled by
        /// <see cref="CreateWritableClassValue"/>.
        ///
        /// <para><paramref name="constructionCtx"/> is the caller's LIVE
        /// evaluator context, already carrying this construction's frame. It
        /// has to be threaded rather than re-seeded: a member initializer met
        /// while filling defaults evaluates on it, and a fresh context would
        /// reset the construction stack, the NSFunction call stack, the
        /// dialogue memory store, <c>__context__</c>, and the allocation
        /// tracker — turning a cyclic graph into unbounded native recursion
        /// instead of a depth-cap diagnostic.</para>
        /// </summary>
        internal static RuntimeConstructedClassValue CreateRuntimeClassValue(
            NeoClient client,
            ClassTypeInfo classTypeInfo,
            IReadOnlyList<RuntimeConstructorField> fields,
            Func<object?, NeoConstructorValueReference?> valueReference,
            NeoScript.NSGetterEvaluator.Context constructionCtx)
        {
            AssertMemberWiseConstructionIsAvailable(
                client,
                classTypeInfo.classId);
            return CreateSuppliedClassValueData(
                client,
                classTypeInfo,
                fields,
                valueReference,
                new NeoConstructionScope(client, constructionCtx),
                trustedRuntimeRows: true);
        }

        /// <summary>
        /// Materializes a constructor whose immutable schema/field metadata was
        /// already validated before its value expressions ran. Keeping the plan
        /// avoids resolving and validating the same merged schema a second time
        /// for every eager nested constructor. <paramref name="rootGenericBindings"/>
        /// is a replayed instance's stamp, which the root stores in place of
        /// the one its construction closes.
        /// </summary>
        internal static RuntimeConstructedClassValue CreateRuntimeClassValue(
            NeoClient client,
            ClassTypeInfo classTypeInfo,
            IReadOnlyList<RuntimeConstructorField> fields,
            RuntimeConstructorMetadata metadata,
            Func<object?, NeoConstructorValueReference?> valueReference,
            NeoScript.NSGetterEvaluator.Context constructionCtx,
            IReadOnlyDictionary<string, TypeBinding>? rootGenericBindings = null)
        {
            return CreateSuppliedClassValueData(
                client,
                classTypeInfo,
                fields,
                valueReference,
                new NeoConstructionScope(client, constructionCtx),
                validatedMetadata: metadata,
                trustedRuntimeRows: true,
                rootGenericBindings: rootGenericBindings);
        }

        /// <summary>
        /// P49 §1.3/§1.4 — a class that declares a required constructor cannot
        /// be materialized member-wise. The header parameter list <i>is</i> the
        /// statement that those values are not optional, so
        /// <c>new Foo { Bar = "bar" }</c> and the generated member-wise factory
        /// — the two paths that settle members without invoking a
        /// constructor — are both closed. Settling a member is not the same as
        /// satisfying the constructor, and a class with two construction
        /// contracts is the incoherence P49 exists to remove.
        ///
        /// <para>The compiler rejects both call sites, so reaching here means
        /// stale generated code or stale IR. An unresolvable class is left to
        /// the ordinary missing-class diagnostic rather than reported twice.
        /// </para>
        /// </summary>
        private static void AssertMemberWiseConstructionIsAvailable(
            NeoClient client,
            string classId)
        {
            if (!client.TryGetClass(classId, out NeoSchemaClass? schemaClass))
            {
                return;
            }
            string? requiredConstructorId = schemaClass!.requiredConstructorId;
            if (string.IsNullOrEmpty(requiredConstructorId))
                return;
            ConstructorRecord record = RequireConstructorRecord(
                client,
                classId,
                schemaClass.name,
                requiredConstructorId!);
            throw new InvalidOperationException(
                $"Class '{schemaClass.name}' declares a required constructor ({RequiredConstructorParameters(record)}), so it cannot be constructed without one.");
        }

        /// <summary>
        /// The required constructor's parameter names, in declaration order —
        /// the shortest statement of what a caller has to supply, and shared by
        /// both §1.3 rejections so they name the contract identically.
        /// </summary>
        private static string RequiredConstructorParameters(
            ConstructorRecord record)
        {
            var parameters = new List<string>(record.argumentTypes.Length);
            foreach (FunctionArgumentTypeInfo argument in record.argumentTypes)
            {
                parameters.Add(argument.name);
            }
            return string.Join(", ", parameters);
        }

        private static NeoMemberClassWritable CreateSuppliedClassValue(
            NeoClient client,
            ClassTypeInfo classTypeInfo,
            IReadOnlyList<RuntimeConstructorField> fields,
            Func<object?, NeoConstructorValueReference?> valueReference,
            NeoConstructionScope? constructionScope = null,
            bool requireSuppliedRequiredFields = true,
            bool requireCompleteRoot = true,
            RuntimeConstructorMetadata? validatedMetadata = null,
            bool trustedRuntimeRows = false)
        {
            RuntimeConstructedClassValue constructed =
                CreateSuppliedClassValueData(
                    client,
                    classTypeInfo,
                    fields,
                    valueReference,
                    constructionScope,
                    requireSuppliedRequiredFields,
                    requireCompleteRoot,
                    validatedMetadata,
                    trustedRuntimeRows);
            return new NeoMemberClassWritable(
                client,
                constructed.member,
                constructed.value.id,
                NeoValueOwnership.Session);
        }

        // Never written: the field values of a construction that supplies none.
        private static readonly Dictionary<string, string> NoSuppliedFieldValues = new();

        private static RuntimeConstructedClassValue
            CreateSuppliedClassValueData(
            NeoClient client,
            ClassTypeInfo classTypeInfo,
            IReadOnlyList<RuntimeConstructorField> fields,
            Func<object?, NeoConstructorValueReference?> valueReference,
            NeoConstructionScope? constructionScope = null,
            bool requireSuppliedRequiredFields = true,
            bool requireCompleteRoot = true,
            RuntimeConstructorMetadata? validatedMetadata = null,
            bool trustedRuntimeRows = false,
            IReadOnlyDictionary<string, TypeBinding>? rootGenericBindings = null)
        {
            using var listenerCapture = client.BeginConstructionListeners(onlyIfNeeded: true);
            RuntimeConstructorMetadata metadata = validatedMetadata
                ?? ValidateRuntimeClassConstructorMetadataCore(
                    client,
                    classTypeInfo,
                    fields,
                    requireSuppliedRequiredFields);

            NeoConstructionScope scope = constructionScope
                ?? new NeoConstructionScope(client, null);
            // Only a supplied field writes these, and the core copies both, so
            // a construction that supplies none shares the empty ones.
            Dictionary<string, string> value = NoSuppliedFieldValues;
            IReadOnlyList<MemberValue> valueRows = Array.Empty<MemberValue>();
            List<MemberValue>? rows = null;
            if (fields.Count > 0)
            {
                value = new Dictionary<string, string>();
                rows = new List<MemberValue>();
                valueRows = rows;
            }
            NeoTimestamp? nowIso = null;
            for (int fieldIndex = 0; fieldIndex < fields.Count; fieldIndex++)
            {
                RuntimeConstructorField field = fields[fieldIndex];
                Member member = metadata.membersBySchemaKey[field.schemaKey];
                if (field.value is null
                    && !RequiresRuntimeConstructorArgument(member))
                {
                    // Matches generated C# optional parameters: null means the
                    // field is omitted and its ordinary constructor/default
                    // behavior applies.
                    continue;
                }
                string? fieldValueId = MaterializeRuntimeConstructorValue(
                    client,
                    member,
                    field.value,
                    rows!,
                    nowIso ??= scope.ExistingEvaluationContext is { } fieldContext
                        ? fieldContext.allocationTracker.ConstructionTimestamp
                        : NeoTimestamp.Now(),
                    valueReference,
                    member.ownerEnvironment ?? metadata.genericEnv,
                    $"{classTypeInfo.classId}.{field.schemaKey}",
                    scope);
                if (fieldValueId is not null)
                {
                    value[field.schemaKey] = fieldValueId;
                }
            }
            var constructed = CreateWritableClassValueDataCore(
                client,
                classTypeInfo.classId,
                value,
                valueRows,
                scope,
                requireCompleteRoot,
                trustedRuntimeRows,
                trustedRuntimeRows ? metadata.classPlan : null,
                genericBindings: rootGenericBindings is null
                    ? ConstructedRootGenericBindings(client, classTypeInfo.classId, metadata.genericEnv)
                    : new Dictionary<string, TypeBinding>(rootGenericBindings, StringComparer.Ordinal));
            listenerCapture?.Complete(constructed.value.id);
            return constructed;
        }

        /// <summary>
        /// The bindings that closed a generic construction such as
        /// <c>new Holder&lt;string&gt;()</c>. A Session root has no placement
        /// carrying classArguments, so its methods close <c>T</c> through this
        /// stamp. Mirrors the web's <c>stampConstructedRootGenericBindings</c>.
        /// </summary>
        private static Dictionary<string, TypeBinding>? ConstructedRootGenericBindings(
            NeoClient client,
            string classId,
            IReadOnlyDictionary<string, NeoGenericEnvEntry> genericEnv)
        {
            if (genericEnv.Count == 0
                || !client.TryGetClass(classId, out NeoSchemaClass? schemaClass)
                || schemaClass!.genericParams is null)
            {
                return null;
            }
            List<KeyValuePair<string, NeoGenericEnvEntry>>? entries = null;
            foreach (GenericParamDeclaration parameter in schemaClass.genericParams)
            {
                if (genericEnv.TryGetValue(parameter.id, out NeoGenericEnvEntry? binding) && binding.IsBound)
                    (entries ??= new List<KeyValuePair<string, NeoGenericEnvEntry>>()).Add(new(parameter.id, binding));
            }
            return entries is null ? null : NeoGenericResolution.GenericBindingsStamp(client, entries, genericEnv);
        }

        // -------------------------------------------------------------------
        // P43 §6 — declared constructors.
        // -------------------------------------------------------------------

        /// <summary>
        /// One link of a resolved constructor chain: the record to run plus the
        /// base link its <c>: base(...)</c> clause selected. A null
        /// <see cref="record"/> is the implicit <c>new()</c>. It has
        /// no body of its own but may still invoke a base constructor.
        /// </summary>
        internal sealed class NeoResolvedConstructorLink
        {
            internal ConstructorRecord? record;
            internal NeoResolvedConstructorLink? baseLink;
            /// <summary>
            /// For each of this record's base arguments, the index of the base
            /// parameter it binds. Position-aligned with
            /// <c>record.baseArguments</c> / <c>record.compiledBaseArguments</c>.
            /// </summary>
            internal int[] baseArgumentTargets = Array.Empty<int>();
        }

        /// <summary>
        /// Everything a declared-constructor call needs, resolved and validated
        /// before any argument or field expression is allowed to run.
        /// </summary>
        internal sealed class NeoResolvedDeclaredConstructor
        {
            internal NeoClient client = null!;
            internal ClassTypeInfo classTypeInfo = null!;
            internal NeoSchemaClass schemaClass = null!;
            internal NeoResolvedConstructorLink link = null!;
            internal Dictionary<string, Member> membersBySchemaKey = null!;
            internal RuntimeConstructorMetadata metadata = null!;
            internal IReadOnlyDictionary<string, TypeBinding>? storedGenericBindings;
            /// <summary>
            /// The class's closed generic environment, carried so a value
            /// supplied by generated C# can be expanded against the same
            /// substituted entry members the member-wise factory uses
            /// (P49 §4.4).
            /// </summary>
            internal IReadOnlyDictionary<string, NeoGenericEnvEntry> genericEnv =
                null!;
            /// <summary>The record parameter each call-site argument binds, in call order.</summary>
            internal int[] argumentPositions = Array.Empty<int>();

            /// <summary>
            /// Argument values aligned with the record's parameters, each slot
            /// <see cref="OmittedArgument"/> until the call supplies it
            /// through <see cref="argumentPositions"/>.
            /// </summary>
            internal object?[] NewArgumentValues() => ArgumentValues(null);

            /// <summary><see cref="NewArgumentValues"/> in <paramref name="buffer"/> when it fits.</summary>
            internal object?[] ArgumentValues(object?[]? buffer)
            {
                int arity = link.record?.argumentTypes.Length ?? 0;
                if (arity == 0)
                    return Array.Empty<object?>();
                object?[] values = buffer?.Length == arity ? buffer : new object?[arity];
                if (argumentPositions.Length < arity)
                    Array.Fill(values, OmittedArgument);
                return values;
            }
        }

        /// <summary>
        /// P43 §6.1 — resolves and fully validates a declared-constructor call:
        /// the class and its merged schema, the call-site initializer fields,
        /// the named overload, its parameter set, and the entire base chain.
        /// Deliberately value-free so callers can run it BEFORE evaluating a
        /// single argument, which is what keeps stale IR from triggering
        /// argument side effects.
        /// </summary>
        internal static NeoResolvedDeclaredConstructor ResolveDeclaredConstructor(
            NeoClient client,
            ClassTypeInfo classTypeInfo,
            string? constructorId,
            IReadOnlyList<string> argumentNames,
            IReadOnlyList<RuntimeConstructorField> fields,
            IReadOnlyDictionary<string, TypeBinding>? classArguments = null,
            IReadOnlyDictionary<string, TypeBinding>? storedGenericBindings = null,
            bool replayStoredInstance = false,
            IReadOnlyDictionary<string, NeoGenericEnvEntry>? enclosingEnv = null,
            IReadOnlyDictionary<string, NeoGenericEnvEntry>? slotOwnerEnv = null)
        {
            RuntimeConstructorMetadata metadata =
                ValidateRuntimeClassConstructorMetadataCore(
                    client,
                    classTypeInfo,
                    fields,
                    requireSuppliedRequiredFields: false,
                    classArguments: classArguments,
                    replayStoredInstance: replayStoredInstance,
                    enclosingEnv: enclosingEnv,
                    slotOwnerEnv: slotOwnerEnv);
            if (!client.TryGetClass(classTypeInfo.classId, out NeoSchemaClass? schemaClass))
            {
                throw new InvalidOperationException(
                    $"Declared constructor references missing class '{classTypeInfo.classId}'.");
            }

            NeoResolvedConstructorLink link;
            int[] argumentPositions = Array.Empty<int>();
            if (constructorId is null)
            {
                AssertImplicitConstructionIsAvailable(client, schemaClass!);
                if (argumentNames.Count != 0)
                {
                    throw new InvalidOperationException(
                        $"Declared constructor call on '{schemaClass!.name}' supplies {argumentNames.Count} arguments but resolved to the implicit parameterless constructor. Regenerate the NeoScript IR from the current schema.");
                }
                link = new NeoResolvedConstructorLink();
                if (schemaClass!.constructorIds is not { Length: > 0 })
                {
                    ConstructorRecord? implicitBase = ResolveImplicitBaseConstructor(client, schemaClass, null);
                    if (implicitBase is not null)
                        link.baseLink = ResolveConstructorLink(client, implicitBase, new HashSet<string>());
                }
            }
            else
            {
                ConstructorRecord record = RequireConstructorRecord(
                    client,
                    classTypeInfo.classId,
                    schemaClass!.name,
                    constructorId);
                AssertDeclaredArgumentNamesMatch(
                    schemaClass.name,
                    record,
                    argumentNames);
                argumentPositions = new int[argumentNames.Count];
                for (int i = 0; i < argumentPositions.Length; i++)
                    argumentPositions[i] = Array.FindIndex(record.argumentTypes, argument => argument.name == argumentNames[i]);
                link = ResolveConstructorLink(client, record, new HashSet<string>());
            }
            AssertBaseInitializerFieldsResolve(
                link,
                metadata.membersBySchemaKey,
                schemaClass!.name);

            return new NeoResolvedDeclaredConstructor
            {
                client = client,
                classTypeInfo = classTypeInfo,
                schemaClass = schemaClass!,
                link = link,
                membersBySchemaKey = metadata.membersBySchemaKey,
                metadata = metadata,
                genericEnv = metadata.genericEnv,
                storedGenericBindings = storedGenericBindings,
                argumentPositions = argumentPositions,
            };
        }

        private static ConstructorRecord RequireConstructorRecord(
            NeoClient client,
            string classId,
            string className,
            string constructorId)
        {
            if (!client.TryGetConstructor(constructorId, out ConstructorRecord? record))
            {
                throw new InvalidOperationException(
                    $"Declared constructor '{constructorId}' on class '{className}' is missing from the export. Run `neo pull` and `neo export`.");
            }
            if (record!.classId != classId)
            {
                throw new InvalidOperationException(
                    $"Declared constructor '{constructorId}' belongs to class '{record.classId}', not '{classId}'. Regenerate the NeoScript IR from the current schema.");
            }
            return record;
        }

        /// <summary>
        /// P49 §1.3 — a class that declares a required constructor has no
        /// implicit <c>new()</c>: the parameter list on its header is the
        /// statement that those values are not optional. The compiler rejects
        /// the call site too, so reaching this means stale IR or stale
        /// generated code — and failing here rather than constructing is what
        /// keeps a half-settled instance from being published.
        /// </summary>
        private static void AssertImplicitConstructionIsAvailable(
            NeoClient client,
            NeoSchemaClass schemaClass)
        {
            string? requiredConstructorId = schemaClass.requiredConstructorId;
            if (string.IsNullOrEmpty(requiredConstructorId))
                return;
            ConstructorRecord record = RequireConstructorRecord(
                client,
                schemaClass.id,
                schemaClass.name,
                requiredConstructorId!);
            throw new InvalidOperationException(
                $"Class '{schemaClass.name}' declares a required constructor ({RequiredConstructorParameters(record)}) and cannot be constructed with the implicit parameterless new. Regenerate the NeoScript IR from the current schema.");
        }

        /// <summary>
        /// P49 §1.5 — every base-clause initializer key must name a stored
        /// member of the class under construction. Checked here, with the rest
        /// of the call shape, so a stale block fails before any expression runs
        /// — the same metadata-before-values ordering the call-site block gets.
        /// </summary>
        private static void AssertBaseInitializerFieldsResolve(
            NeoResolvedConstructorLink link,
            IReadOnlyDictionary<string, Member> membersBySchemaKey,
            string className)
        {
            for (NeoResolvedConstructorLink? current = link;
                 current is not null;
                 current = current.baseLink)
            {
                ConstructorRecord? record = current.record;
                if (record?.baseInitializerFields is null)
                    continue;
                foreach (ConstructorBaseInitializerField field
                         in record.baseInitializerFields)
                {
                    if (!membersBySchemaKey.TryGetValue(
                            field.name,
                            out Member? member))
                    {
                        throw new InvalidOperationException(
                            $"Declared constructor '{record.id}' settles base member '{field.name}', which class '{className}' does not declare. Regenerate the NeoScript IR from the current schema.");
                    }
                    if (!IsStoredConstructorMember(member))
                    {
                        throw new InvalidOperationException(
                            $"Declared constructor '{record.id}' settles base member '{field.name}', which is not a stored member.");
                    }
                }
            }
        }

        /// <summary>
        /// P65 §2.2 subset matching: the call must cover every non-defaulted
        /// parameter and name no unknown parameter. With duplicates rejected,
        /// those two checks also bound the total at the full arity. The
        /// coverage check runs first so an uncovered required parameter keeps
        /// its pre-P65 error.
        /// </summary>
        private static void AssertDeclaredArgumentNamesMatch(
            string className,
            ConstructorRecord record,
            IReadOnlyList<string> argumentNames)
        {
            var supplied = new HashSet<string>(StringComparer.Ordinal);
            foreach (string name in argumentNames)
            {
                if (!supplied.Add(name))
                {
                    throw new InvalidOperationException(
                        $"Declared constructor call on class '{className}' supplies argument '{name}' more than once.");
                }
            }
            var declared = new HashSet<string>(StringComparer.Ordinal);
            foreach (FunctionArgumentTypeInfo argument in record.argumentTypes)
            {
                declared.Add(argument.name);
                if (supplied.Contains(argument.name))
                    continue;
                if (NeoParameterDefaults.HasDefault(argument))
                    continue;
                throw new InvalidOperationException(
                    $"Declared constructor '{record.id}' on class '{className}' is missing argument '{argument.name}'. Regenerate the NeoScript IR from the current schema.");
            }
            foreach (string name in argumentNames)
            {
                if (declared.Contains(name))
                    continue;
                throw new InvalidOperationException(
                    $"Declared constructor '{record.id}' on class '{className}' names unknown argument '{name}'. Regenerate the NeoScript IR from the current schema.");
            }
        }

        /// <summary>
        /// P43 §6.1 — walks the <c>: base(...)</c> chain, resolving each base
        /// overload by argument-name set. A class that declares constructors
        /// but no parameterless one must be reached through an explicit clause;
        /// otherwise the base's parameterless constructor runs implicitly, as
        /// in C#.
        /// </summary>
        internal static NeoResolvedConstructorLink ResolveConstructorLink(
            NeoClient client,
            ConstructorRecord record,
            HashSet<string> visited)
        {
            if (!visited.Add(record.id))
            {
                throw new InvalidOperationException(
                    $"Declared constructor '{record.id}' has a cyclic base chain.");
            }
            var link = new NeoResolvedConstructorLink { record = record };
            if (!client.TryGetClass(record.classId, out NeoSchemaClass? owningClass))
            {
                throw new InvalidOperationException(
                    $"Declared constructor '{record.id}' references missing class '{record.classId}'.");
            }
            string? baseClassId = owningClass!.extendsClassId;
            ConstructorBaseArgument[] baseArguments =
                record.baseArguments ?? Array.Empty<ConstructorBaseArgument>();
            AssertBaseInitializerBlockIsCompiled(record, owningClass, baseClassId);

            if (baseArguments.Length == 0)
            {
                ConstructorRecord? implicitBase = ResolveImplicitBaseConstructor(
                    client,
                    owningClass,
                    record);
                if (implicitBase is not null)
                {
                    link.baseLink = ResolveConstructorLink(client, implicitBase, visited);
                }
                return link;
            }

            if (string.IsNullOrEmpty(baseClassId))
            {
                throw new InvalidOperationException(
                    $"Declared constructor '{record.id}' on class '{owningClass.name}' has a base clause but the class extends nothing.");
            }
            FunctionWithReturnType[] compiled =
                record.compiledBaseArguments
                ?? throw new InvalidOperationException(
                    $"Declared constructor '{record.id}' has base arguments with no compiled getters. Run `neo pull` and `neo export`.");
            if (compiled.Length != baseArguments.Length)
            {
                throw new InvalidOperationException(
                    $"Declared constructor '{record.id}' has {baseArguments.Length} base arguments but {compiled.Length} compiled base getters. Run `neo pull` and `neo export`.");
            }

            var names = new List<string>(baseArguments.Length);
            foreach (ConstructorBaseArgument argument in baseArguments)
            {
                names.Add(argument.name);
            }
            ConstructorRecord baseRecord = ResolveBaseOverloadByNameSet(
                client,
                baseClassId!,
                record,
                names);
            link.baseArgumentTargets = new int[baseArguments.Length];
            for (int i = 0; i < baseArguments.Length; i++)
            {
                link.baseArgumentTargets[i] = IndexOfArgument(
                    baseRecord,
                    baseArguments[i].name,
                    record.id);
            }
            link.baseLink = ResolveConstructorLink(client, baseRecord, visited);
            return link;
        }

        /// <summary>
        /// P49 §1.5 — a base initializer block is a base clause in its own
        /// right, so it is checked even when the clause passes no arguments:
        /// <c>: Foo { Bar = bar }</c> is the shape a base with no constructor
        /// at all is settled through.
        /// </summary>
        private static void AssertBaseInitializerBlockIsCompiled(
            ConstructorRecord record,
            NeoSchemaClass owningClass,
            string? baseClassId)
        {
            ConstructorBaseInitializerField[] baseInitializerFields =
                record.baseInitializerFields
                ?? Array.Empty<ConstructorBaseInitializerField>();
            if (baseInitializerFields.Length == 0)
                return;
            if (string.IsNullOrEmpty(baseClassId))
            {
                throw new InvalidOperationException(
                    $"Declared constructor '{record.id}' on class '{owningClass.name}' has a base initializer block but the class extends nothing.");
            }
            FunctionWithReturnType[] compiled =
                record.compiledBaseInitializerFields
                ?? Array.Empty<FunctionWithReturnType>();
            if (compiled.Length != baseInitializerFields.Length)
            {
                throw new InvalidOperationException(
                    $"Declared constructor '{record.id}' has {baseInitializerFields.Length} base initializer fields but {compiled.Length} compiled getters. Run `neo pull` and `neo export`.");
            }
        }

        internal static bool HasImplicitBaseConstructor(NeoClient client, string classId) =>
            client.TryGetClass(classId, out NeoSchemaClass? schemaClass)
            && schemaClass.constructorIds is not { Length: > 0 }
            && string.IsNullOrEmpty(schemaClass.requiredConstructorId)
            && ConstructorDeclaringBase(client, schemaClass) is not null;

        private static NeoSchemaClass? ConstructorDeclaringBase(NeoClient client, NeoSchemaClass owningClass)
        {
            // Skip implicit links. Only the nearest declaration can receive base().
            string? id = owningClass.extendsClassId;
            for (int depth = 0; !string.IsNullOrEmpty(id); depth++)
            {
                if (depth >= client.classes.Count)
                    throw new InvalidOperationException($"Class '{owningClass.name}' has a cyclic base chain.");
                if (!client.TryGetClass(id!, out NeoSchemaClass? parent))
                    throw new InvalidOperationException($"Class '{owningClass.name}' extends missing class '{id}'.");
                if (parent.constructorIds is { Length: > 0 } || !string.IsNullOrEmpty(parent.requiredConstructorId))
                    return parent;
                id = parent.extendsClassId;
            }
            return null;
        }

        private static ConstructorRecord? ResolveImplicitBaseConstructor(
            NeoClient client,
            NeoSchemaClass owningClass,
            ConstructorRecord? record)
        {
            NeoSchemaClass? baseClass = ConstructorDeclaringBase(client, owningClass);
            if (baseClass is null)
                return null;
            IReadOnlyList<string> baseConstructorIds = ResolvableConstructorIds(baseClass);
            foreach (string candidateId in baseConstructorIds)
            {
                ConstructorRecord candidate = RequireConstructorRecord(
                    client,
                    baseClass.id,
                    baseClass.name,
                    candidateId);
                // P65 §2.3: a constructor whose every parameter is defaulted
                // is parameterless-callable — a zero-parameter list satisfies
                // this vacuously.
                if (AllParametersDefaulted(candidate))
                    return candidate;
            }
            // Header construction may use only the base member initializers.
            // A required base constructor must still receive its arguments.
            if (record is not null && owningClass.requiredConstructorId == record.id &&
                string.IsNullOrEmpty(baseClass.requiredConstructorId))
            {
                return null;
            }
            throw new InvalidOperationException(
                $"Class '{owningClass.name}' must call a base constructor: '{baseClass.name}' declares constructors but none parameterless.");
        }

        private static ConstructorRecord ResolveBaseOverloadByNameSet(
            NeoClient client,
            string baseClassId,
            ConstructorRecord record,
            IReadOnlyList<string> argumentNames)
        {
            if (!client.TryGetClass(baseClassId, out NeoSchemaClass? baseClass))
            {
                throw new InvalidOperationException(
                    $"Declared constructor '{record.id}' extends missing class '{baseClassId}'.");
            }
            IReadOnlyList<string> baseConstructorIds =
                ResolvableConstructorIds(baseClass!);
            var supplied = new HashSet<string>(argumentNames, StringComparer.Ordinal);
            if (supplied.Count != argumentNames.Count)
            {
                throw new InvalidOperationException(
                    $"Declared constructor '{record.id}' names a base argument more than once.");
            }
            // P65 §2.2 subset matching with C#'s betterness: the clause must
            // cover every non-defaulted parameter and name no unknown
            // parameter; among the matches, the candidate filling in the
            // fewest defaults wins, and a tie is ambiguous.
            var matches = new List<ConstructorRecord>();
            foreach (string candidateId in baseConstructorIds)
            {
                ConstructorRecord candidate = RequireConstructorRecord(
                    client,
                    baseClassId,
                    baseClass.name,
                    candidateId);
                if (!ArgumentNameSetMatches(candidate, supplied))
                    continue;
                matches.Add(candidate);
            }
            if (matches.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Declared constructor '{record.id}' base call matches no constructor of class '{baseClass.name}'.");
            }
            int fewestFillIns = int.MaxValue;
            foreach (ConstructorRecord candidate in matches)
            {
                fewestFillIns = Math.Min(
                    fewestFillIns,
                    candidate.argumentTypes.Length - supplied.Count);
            }
            ConstructorRecord? match = null;
            foreach (ConstructorRecord candidate in matches)
            {
                if (candidate.argumentTypes.Length - supplied.Count != fewestFillIns)
                {
                    continue;
                }
                if (match is not null)
                {
                    throw new InvalidOperationException(
                        $"Declared constructor '{record.id}' base call is ambiguous between '{match.id}' and '{candidate.id}' on class '{baseClass.name}'.");
                }
                match = candidate;
            }
            if (match is null)
            {
                throw new InvalidOperationException(
                    $"Declared constructor '{record.id}' resolved its base call to an empty betterness set on class '{baseClass.name}'.");
            }
            return match;
        }

        /// <summary>
        /// P49 §1.1 — every constructor a class can be reached through. A
        /// required constructor is deliberately absent from
        /// <c>constructorIds</c> because it is the class's only one (§1.3), so
        /// base resolution has to consult both fields or a subclass could never
        /// call the base constructor of a class that declares one.
        /// </summary>
        private static IReadOnlyList<string> ResolvableConstructorIds(
            NeoSchemaClass schemaClass)
        {
            string[] declared = schemaClass.constructorIds ?? Array.Empty<string>();
            string? requiredConstructorId = schemaClass.requiredConstructorId;
            if (string.IsNullOrEmpty(requiredConstructorId))
                return declared;
            var all = new List<string>(declared.Length + 1)
            {
                requiredConstructorId!,
            };
            all.AddRange(declared);
            return all;
        }

        /// <summary>
        /// P65 §2.2's subset rule: the supplied names must cover every
        /// non-defaulted parameter and name no unknown parameter. With no
        /// defaults in play this degenerates to P43's exact name-set match.
        /// </summary>
        private static bool ArgumentNameSetMatches(
            ConstructorRecord record,
            HashSet<string> supplied)
        {
            int covered = 0;
            foreach (FunctionArgumentTypeInfo argument in record.argumentTypes)
            {
                if (supplied.Contains(argument.name))
                {
                    covered++;
                    continue;
                }
                if (!NeoParameterDefaults.HasDefault(argument))
                    return false;
            }
            return covered == supplied.Count;
        }

        /// <summary>
        /// P65 §2.3 — whether every parameter is defaulted, which makes the
        /// constructor parameterless-callable. Vacuously true for an empty
        /// parameter list.
        /// </summary>
        private static bool AllParametersDefaulted(ConstructorRecord record)
        {
            foreach (FunctionArgumentTypeInfo argument in record.argumentTypes)
            {
                if (!NeoParameterDefaults.HasDefault(argument))
                    return false;
            }
            return true;
        }

        private static int IndexOfArgument(
            ConstructorRecord record,
            string name,
            string callerConstructorId)
        {
            for (int i = 0; i < record.argumentTypes.Length; i++)
            {
                if (record.argumentTypes[i].name == name)
                    return i;
            }
            throw new InvalidOperationException(
                $"Declared constructor '{callerConstructorId}' binds base argument '{name}', which constructor '{record.id}' does not declare.");
        }

        /// <summary>
        /// P43 §6.1 — runs the four construction steps in order:
        /// <list type="number">
        ///   <item><description>member initializers (including computed ones),
        ///   </description></item>
        ///   <item><description>the base constructor chain, each link followed
        ///   by its own base-clause initializer block (P49 §1.5),
        ///   </description></item>
        ///   <item><description>this constructor's body against the constructed
        ///   root,</description></item>
        ///   <item><description>the call-site initializer block, which
        ///   overwrites whatever steps 1–3 wrote.</description></item>
        /// </list>
        /// Step 4 winning is deliberate and matches C#: precedence stays static
        /// rather than depending on which branch the body took. It is also what
        /// P49 §2.5 pins for the one collision the two blocks can have — a base
        /// clause and a call site setting the same inherited member — since the
        /// call site is the only one of the two visible from where the author
        /// is standing.
        /// </summary>
        internal static NeoMemberClassWritable ConstructDeclaredClassValue(
            NeoResolvedDeclaredConstructor resolved,
            object?[] argumentValues,
            IReadOnlyList<RuntimeConstructorField> fields,
            NeoScript.NSGetterEvaluator.Context ctx,
            Action<NeoScript.NSGetterEvaluator.Context, int>? evaluateFieldValues = null,
            bool bindsOnRead = false,
            bool replayDefaultRoot = false)
        {
            RuntimeConstructedClassValue constructed = ConstructDeclaredClassValueData(
                resolved, argumentValues, fields, ctx, evaluateFieldValues, replayDefaultRoot);
            return WrapConstructedClassValue(resolved.client, constructed, ctx, bindsOnRead);
        }

        private static NeoMemberClassWritable WrapConstructedClassValue(
            NeoClient client, RuntimeConstructedClassValue constructed,
            NeoScript.NSGetterEvaluator.Context ctx, bool bindsOnRead = false)
        {
            try
            {
                using var wrapperReads = client.SuppressValueReads();
                return new NeoMemberClassWritable(client, constructed.member,
                    constructed.value.id, constructed.ownership, bindsOnRead);
            }
            catch
            {
                ReclaimFailedConstruction(client, constructed.value.id, ctx);
                throw;
            }
        }

        // NeoScript needs the constructed rows, not a temporary tree of C#
        // wrappers and subscriptions. Share the construction semantics and only
        // create wrappers for the generated C# API that actually returns them.
        internal static RuntimeConstructedClassValue ConstructDeclaredClassValueData(
            NeoResolvedDeclaredConstructor resolved,
            object?[] argumentValues,
            IReadOnlyList<RuntimeConstructorField> fields,
            NeoScript.NSGetterEvaluator.Context ctx,
            Action<NeoScript.NSGetterEvaluator.Context, int>? evaluateFieldValues = null,
            bool replayDefaultRoot = false,
            IReadOnlyDictionary<string, JToken?>? replayedArguments = null)
        {
            NeoClient client = resolved.client;
            var hostOut = NeoOutArgument.Bind(ref argumentValues, resolved.link.record?.argumentTypes ?? Array.Empty<FunctionArgumentTypeInfo>());
            if (!replayDefaultRoot)
                ValidateBoxedConstructorArguments(resolved, argumentValues, ctx);
            using var replayCapture = client.BeginNestedConstructorCapture();
            using var listenerCapture = client.BeginConstructionListeners();
            // P130 §4: the construction's rows take only their own reads.
            // What chose the class stays with the caller, and arguments
            // reach the rows through the parameters that read them.
            NeoClient.ReadFrame? readFrame = client.EnterReadFrame();
            int frame =
                EnterConstructionFrame(ctx, resolved.schemaClass.name, ref resolved.metadata.constructionFrames);
            try
            {
                object?[] positionalArguments = FillDeclaredArguments(resolved, argumentValues);
                NeoClient.CopyArgumentTaint(argumentValues, positionalArguments);
                var initializerArguments = PrepareConstructorInitializerArguments(client, resolved.link, positionalArguments, resolved.genericEnv, ctx);
                var scope = new NeoConstructionScope(
                    client,
                    ctx,
                    initializerArguments,
                    resolved.classTypeInfo.classId)
                {
                    ReplayDefaultRoot = replayDefaultRoot,
                };

                // Step 1 — member initializers. No fields are supplied here: an
                // overridden member's initializer still RUNS and is then overwritten
                // by step 4 (§1.2), which is observably different from never
                // running it.
                RuntimeConstructedClassValue constructed = CreateSuppliedClassValueData(
                    client,
                    resolved.classTypeInfo,
                    Array.Empty<RuntimeConstructorField>(),
                    scope.ValueReference,
                    scope,
                    requireSuppliedRequiredFields: false,
                    requireCompleteRoot: false,
                    validatedMetadata: resolved.metadata,
                    trustedRuntimeRows: true,
                    rootGenericBindings: resolved.storedGenericBindings);
                ObjectMemberValue root = constructed.value;

                // `CreateSuppliedClassValueData` PUBLISHES the whole graph, and every
                // step below can throw — a constructor body may `throw` outright.
                // A failure therefore has to reclaim what step 1 published, or the
                // rows stay in sessionData forever: the evaluator's terminal
                // reclamation sweep only walks roots it was told about, and the
                // Save-ownership garbage collector never sees a parentless Session
                // row. Reclaiming here rather than registering the root with the
                // allocation tracker is deliberate: this method also serves the
                // generated-C# seam, whose context has no enclosing execution, so a
                // registered root would be swept by the FIRST nested body's
                // allocation scope closing mid-construction.
                try
                {
                    using var replayRoot = replayDefaultRoot
                        ? client.BindStoredConstructorReplayRoot(root)
                        : (NeoClient.StoredConstructorReplayRootScope?)null;
                    // Steps 2 and 3 — base chain then this body, both against the
                    // same `this`.
                    object? thisValue = NeoScript.NSGetterEvaluator.UnwrapRow(
                        root,
                        ctx,
                        NeoValueOwnership.Session);
                    RunDeclaredConstructorChain(
                        client,
                        resolved,
                        resolved.link,
                        positionalArguments,
                        thisValue,
                        root.id,
                        ctx,
                        initializerArguments,
                        depth: 0);

                    // Step 4 — the call site wins. Its expressions are evaluated
                    // HERE, after the body, exactly as C# runs an object
                    // initializer once the constructor has returned: a field
                    // expression that observes state the body wrote must see the
                    // post-body value. (The legacy schema-derived
                    // `classConstructor` arm has no body and stays eval-first on
                    // both runtimes.)
                    RuntimeConstructorField[]? entry = null;
                    for (int index = 0; index < fields.Count; index++)
                    {
                        using (replayCapture?.ReadCallSite())
                            evaluateFieldValues?.Invoke(ctx, index);
                        entry ??= new RuntimeConstructorField[1];
                        entry[0] = fields[index];
                        ApplyDeclaredConstructorFields(client, resolved, root.id, entry, ctx);
                    }

                    AssertDeclaredConstructorRootIsComplete(client, resolved, root.id);
                    StampConstructedInstanceProvenance(
                        client,
                        resolved,
                        argumentValues,
                        root.id,
                        ctx,
                        scope,
                        replayedArguments);
                    ReplayImmutableMembers(client, root, ctx);
                }
                catch
                {
                    ReclaimFailedConstruction(client, root.id, ctx);
                    throw;
                }
                if (!client.TryGetConstructedRow(
                        root.id,
                        out ObjectMemberValue? current,
                        out NeoValueOwnership ownership))
                    throw new InvalidOperationException($"Declared constructor lost root '{root.id}'.");
                replayCapture?.Complete(current, fields);
                listenerCapture?.Complete(current.id);
                NeoOutArgument.Complete(hostOut, ctx);
                return new RuntimeConstructedClassValue(current, constructed.member, ownership);
            }
            finally
            {
                ctx.ExitFunction(frame);
                client.ExitReadFrame(readFrame, null);
            }
        }

        /// <summary>
        /// P75 §4 — records the creation recipe on the row construction just
        /// produced. Only the runtime knows which overload ran and what the
        /// arguments evaluated to, so this is the one place a runtime-created
        /// instance becomes a durable sparse root: without the stamp its
        /// omitted members are frozen at their construction-time values and
        /// never track later declaration changes.
        /// </summary>
        private static void StampConstructedInstanceProvenance(
            NeoClient client,
            NeoResolvedDeclaredConstructor resolved,
            object?[] argumentValues,
            string rootValueId,
            NeoScript.NSGetterEvaluator.Context ctx,
            NeoConstructionScope scope,
            IReadOnlyDictionary<string, JToken?>? replayedArguments)
        {
            if (!client.TryGetConstructedRow(
                    rootValueId,
                    out ObjectMemberValue? live,
                    out NeoValueOwnership ownership))
            {
                throw new InvalidOperationException(
                    $"Declared constructor for '{resolved.classTypeInfo.classId}' lost its root row '{rootValueId}' before creation provenance could be recorded.");
            }
            bool unplaced = client.BeginConstructionRoot(rootValueId);
            try
            {
                client.StampLiveConstructionProvenance(
                    live,
                    ownership,
                    resolved.link.record?.id,
                    SerializeConstructionProvenanceArgs(
                        client,
                        resolved.link.record,
                        CollectConstructionProvenanceArgs(client, resolved, argumentValues, ctx, deferLiterals: false, replayedArguments)));
            }
            finally
            {
                if (unplaced)
                    client.EndConstructionRoot(rootValueId);
            }
        }

        /// <summary>
        /// An argument the call omitted, in a declared construction's argument
        /// values and in the provenance it records: the parameter's current
        /// default fills it (P65 §2.5).
        /// </summary>
        internal static readonly object OmittedArgument = new();

        /// <summary>
        /// The P75 constructor arguments a declared construction records, by
        /// position: a finished token, a value
        /// <see cref="NeoClient.ConstructorArgumentToken"/> serializes as is,
        /// or <see cref="OmittedArgument"/>. With
        /// <paramref name="deferLiterals"/>, a local array or tuple of literal
        /// leaves is recorded as a copy, so a construction that never attaches
        /// never publishes argument rows or serializes its literals. A stored
        /// replay decoded its arguments from <paramref name="replayedArguments"/>,
        /// the recipe it replays, so a structured value records as the token
        /// it was decoded from. Serializing the value would only respell that
        /// token: a delegate gains the properties decoding derived, and a
        /// vector's whole numbers gain a fraction. The two recipes share the
        /// token: a recipe changes by replacing an entry, never by editing a
        /// token.
        /// </summary>
        private static object?[] CollectConstructionProvenanceArgs(
            NeoClient client,
            NeoResolvedDeclaredConstructor resolved,
            object?[] argumentValues,
            NeoScript.NSGetterEvaluator.Context ctx,
            bool deferLiterals,
            IReadOnlyDictionary<string, JToken?>? replayedArguments = null)
        {
            ConstructorRecord? record = resolved.link.record;
            if (record is null || record.argumentTypes.Length == 0)
                return Array.Empty<object?>();
            var recorded = new object?[record.argumentTypes.Length];
            for (int index = 0; index < record.argumentTypes.Length; index++)
            {
                FunctionArgumentTypeInfo argument = record.argumentTypes[index];
                if (argument.mode == NeoParameterModeKind.Out)
                {
                    recorded[index] = NeoScript.NeoConstructorOut.Marker();
                    continue;
                }
                // An omitted name with a declared default is filled
                // callee-side (P65 §2.5) and is deliberately NOT recorded:
                // the replay re-reads the parameter's current default, so
                // the instance keeps tracking it.
                object? value = argumentValues[index];
                if (ReferenceEquals(value, OmittedArgument))
                {
                    recorded[index] = OmittedArgument;
                    continue;
                }
                // The kinds replay reads back as a row id are exactly the
                // kinds recorded as one. A structured leaf — a sprite, a
                // vector, a colour — is reference-identified too, so
                // without this narrowing it would be recorded as its row's
                // id and replayed as a JSON literal. Resolving the id may
                // attach the argument, which must happen now. Close nested
                // parameters too, since tuple and collection entries write
                // using the same closed type as fields (P127 §12.1).
                TypeInfo argumentType = NeoNSFunctionRuntime.ContainsGeneric(argument)
                    ? NeoNSFunctionRuntime.ResolveInvocationTypeInfo(
                        client,
                        argument,
                        resolved.genericEnv)
                    : argument;
                argumentType = NeoTypeRules.Declared(argumentType);
                MemberKind declaredKind = argumentType.type;
                string? rowId = NeoTypeSources.ConstructorArgumentStoresRow(declaredKind)
                    ? NeoScript.NSGetterEvaluator.ConstructorReferenceOf(value, ctx)?.valueId
                        ?? ReplayedArgumentRow(replayedArguments, record, index)
                    : null;
                // P127 §1.3. A box or Type value records as the box row it mints.
                bool boxes = declaredKind == MemberKind.Object && value is NeoScript.NeoBox or NeoScript.NeoTypeValue;
                if (declaredKind == MemberKind.Interface && value is NeoScript.NeoBox)
                {
                    throw new NeoScript.NSGetterRuntimeError(
                        $"Passing a value type to interface argument '{NeoClient.ConstructorParameterId(record, index)}' isn't supported yet (P127 B3).");
                }

                // A variant selection records as its {classId, variantId, rowValueId} token.
                if (rowId is null && !boxes && value is not (null or NeoVariantReference)
                    && declaredKind is MemberKind.Class or MemberKind.Interface or MemberKind.Object)
                {
                    throw new NeoScript.NSGetterRuntimeError(
                        $"Constructor aggregate argument '{NeoClient.ConstructorParameterId(record, index)}' has no backing value row.");
                }
                if (rowId is null && (boxes || declaredKind is MemberKind.Tuple or MemberKind.List or MemberKind.Set or MemberKind.Dictionary && value is not null))
                {
                    object?[]? leaves = deferLiterals && value is NeoScript.RuntimeTuple tuple ? tuple.ToArray() : value as object?[];
                    if (deferLiterals && leaves is not null && IsLiteralLeafArray(leaves))
                    {
                        object snapshot = value is NeoScript.RuntimeTuple runtimeTuple
                            ? new NeoScript.RuntimeTuple(CloneLiteralLeafArray(leaves), runtimeTuple.TypeInfo)
                            : CloneLiteralLeafArray(leaves);
                        recorded[index] = new RecordedConstructorCollection(argumentType, snapshot);
                        continue;
                    }
                    // Nested stored collection views carry entry ids, not payloads.
                    // Read them through the ordinary recursive reader before recording the argument.
                    value = NeoScript.NSGetterEvaluator.ResolveStoredCollection(value, ctx);
                    var rows = new List<MemberValue>();
                    Member member = NeoTypeBindingViews.View(NeoTypeBindings.ArgumentOf(NeoTypeRules.Declared(argumentType)));
                    var scope = new NeoConstructionScope(client, ctx);
                    var insertion = new CollectionInsertion(null, ctx, NeoValueOwnership.Session,
                        value is NeoScript.NeoBox box
                            ? BoxedCollectionRefusal(client, box, $"constructor argument '{NeoClient.ConstructorParameterId(record, index)}'")
                            : null, trackCollections: false);
                    rowId = MaterializeRuntimeConstructorValue(client, member, value, rows, NeoTimestamp.Now(),
                        item => NeoScript.NSGetterEvaluator.ConstructorReferenceOf(item, ctx),
                        resolved.genericEnv, argument.name, scope, insertion: insertion);
                    PublishConstructorArgumentRows(client, member, rowId!, rows, scope, argument.name);
                    insertion?.Complete();
                }
                if (!string.IsNullOrEmpty(rowId))
                {
                    // A row id serializes exactly as the string it is.
                    recorded[index] = rowId;
                }
                else if (!ReferenceEquals(argumentType, argument)
                    && NeoStoredNumberJsonConverter.MayHoldStoredNumber(argumentType))
                {
                    // Serialization later sees only the open parameter type.
                    recorded[index] = NeoClient.ConstructorArgumentToken(
                        value,
                        argumentType,
                        $"'{argument.name}' of constructor '{record.id}' on class '{resolved.schemaClass.name}'");
                }
                else if (value is null or string or bool or sbyte or byte or short or ushort
                    or int or uint or long or float or double or decimal)
                {
                    recorded[index] = value;
                }
                else if (value is object?[] entries && IsLiteralLeafArray(entries))
                {
                    recorded[index] = deferLiterals ? CloneLiteralLeafArray(entries) : entries;
                }
                else if (replayedArguments is not null
                    && replayedArguments.TryGetValue(NeoClient.ConstructorParameterId(record, index), out JToken? replayed)
                    && replayed is not null)
                {
                    recorded[index] = replayed;
                }
                else
                {
                    recorded[index] = NeoClient.ConstructorArgumentToken(
                        value,
                        argumentType,
                        $"'{argument.name}' of constructor '{record.id}' on class '{resolved.schemaClass.name}'");
                }
            }
            return recorded;
        }

        /// <summary>The row a replayed recipe names for a collection, tuple or box argument, which decoding copied.</summary>
        private static string? ReplayedArgumentRow(
            IReadOnlyDictionary<string, JToken?>? replayedArguments, ConstructorRecord record, int index) =>
            replayedArguments is not null
            && replayedArguments.TryGetValue(NeoClient.ConstructorParameterId(record, index), out JToken? token)
                ? NeoClient.ConstructorArgumentRowId(token)
                : null;

        private static void PublishConstructorArgumentRows(
            NeoClient client, Member member, string rootId, List<MemberValue> rows, NeoConstructionScope scope, string path)
        {
            MemberValue root = rows.Find(row => row.id == rootId)
                ?? throw new InvalidOperationException($"Constructor argument root '{rootId}' is missing.");
            ConstructedGraphScratch scratch = ConstructedGraphScratch.Rent();
            try
            {
                PrepareConstructedGraph(scratch, client, root, rows, scope,
                    requireCompleteRoot: true, trustedMaterialization: false, trustedRootPlan: null,
                    argumentMember: member, argumentPath: path);
            }
            finally
            {
                ConstructedGraphScratch.Return(scratch);
            }
            List<MemberValue>? imports = NeoTypeSources.PlaceConstructedArgument(client, rootId, member, rows);
            client.PublishConstructedSessionRows(rows);
            if (imports is not null)
                client.SetWritableValues(NeoValueOwnership.Session, imports);
        }

        /// <summary>A detached literal collection or tuple snapshot, materialized only when its construction attaches.</summary>
        private sealed class RecordedConstructorCollection
        {
            internal readonly TypeInfo Type;
            internal readonly object Value;

            internal RecordedConstructorCollection(TypeInfo type, object value)
            {
                Type = type;
                Value = value;
            }
        }

        /// <summary>The recorded arguments as the row's <c>constructorArgs</c>, keyed by parameter id.</summary>
        private static Dictionary<string, JToken?> SerializeConstructionProvenanceArgs(
            NeoClient client,
            ConstructorRecord? record,
            object?[] recorded,
            List<MemberValue>? stagedRows = null)
        {
            var constructorArgs = new Dictionary<string, JToken?>(StringComparer.Ordinal);
            for (int index = 0; index < recorded.Length; index++)
            {
                object? value = recorded[index];
                if (ReferenceEquals(value, OmittedArgument))
                    continue;
                string parameterId = NeoClient.ConstructorParameterId(record!, index);
                if (value is RecordedConstructorCollection collection)
                {
                    var rows = stagedRows ?? new List<MemberValue>();
                    Member member = NeoTypeBindingViews.View(NeoTypeBindings.ArgumentOf(NeoTypeRules.Declared(collection.Type)));
                    var scope = new NeoConstructionScope(client, null);
                    string rowId = MaterializeRuntimeConstructorValue(client, member, collection.Value,
                        rows, NeoTimestamp.Now(), NoValueReference, NeoGenericResolution.EmptyEnv, parameterId, scope)!;
                    value = rowId;
                    if (stagedRows is null)
                        PublishConstructorArgumentRows(client, member, rowId, rows, scope, parameterId);
                }
                constructorArgs[parameterId] = value as JToken
                    ?? NeoClient.ConstructorArgumentToken(value, record!.argumentTypes[index], parameterId);
            }
            return constructorArgs;
        }

        /// <summary>
        /// Entries whose recorded JSON a copy can pin: scalars, vectors and
        /// colors.
        /// </summary>
        private static bool IsLiteralLeafArray(object?[] entries)
        {
            foreach (object? entry in entries)
            {
                if (entry is not (null or string or bool or double or int or long or float
                    or NeoVector2Value or NeoColorValue))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// A copy of a literal leaf array that later writes cannot reach: a
        /// vector or color read from a row is that row's cached payload, which
        /// a write patches in place.
        /// </summary>
        private static object?[] CloneLiteralLeafArray(object?[] entries)
        {
            var copy = new object?[entries.Length];
            for (int index = 0; index < entries.Length; index++)
            {
                copy[index] = entries[index] switch
                {
                    NeoVector3Value vector3 => CloneVector3(vector3),
                    NeoVector2Value vector2 => CloneVector2(vector2),
                    NeoColorValue color => CloneColor(color),
                    var entry => entry,
                };
            }
            return copy;
        }

        /// <summary>
        /// Withdraws the instance graph a failed construction had already
        /// published, using the same removal + wrapper-disposal + cache-eviction
        /// trio the evaluator's terminal reclamation sweep uses.
        /// </summary>
        /// <summary>
        /// A finished runtime construction stores no Immutable value. Its
        /// Immutable members were evaluated for the constructor; the graph now
        /// drops them and reads the replay's per-instance values, exactly as
        /// it will after a reload.
        /// </summary>
        internal static void ReplayImmutableMembers(
            NeoClient client,
            ObjectMemberValue root,
            NeoScript.NSGetterEvaluator.Context? ctx)
        {
            if (client.IsReplayingVirtualInstance)
                return;
            if (root.classId is not null && !ClassMayOwnImmutable(client, root.classId))
                return;
            if (!client.TryGetConstructedRow<ObjectMemberValue>(root.id, out _, out NeoValueOwnership ownership))
                return;
            IReadOnlyCollection<string> removed = client.ReplayImmutableMembers(ownership, root.id);
            if (removed.Count == 0)
                return;
            client.DisposeWrappersTouchingRows(removed);
            if (ctx is not null)
                NeoScript.NSGetterEvaluator.EvictCachedRows(ctx, ownership, removed);
        }

        /// <summary>
        /// Whether an instance of the class can own an Immutable member at any
        /// depth. A member that can hold a class instance may hold a subclass
        /// that declares one, so it answers yes.
        /// </summary>
        private static bool ClassMayOwnImmutable(NeoClient client, string classId)
        {
            ConstructorSchemaCache cache = ConstructorSchemaCaches.GetOrCreateValue(client);
            lock (cache.gate)
            {
                if (cache.mayOwnImmutable.TryGetValue(classId, out bool cached))
                    return cached;
            }
            bool owns = false;
            IList<MergedSchemaEntry> schema = NeoSchemaClassInheritance.MergeInstanceSchema(
                client.ResolveClassInheritanceChain(classId),
                id => client.TryGetMember(id, out Member? member) ? member : null);
            foreach (MergedSchemaEntry entry in schema)
            {
                if (MayOwnImmutable(client, entry.memberId))
                {
                    owns = true;
                    break;
                }
            }
            lock (cache.gate)
                cache.mayOwnImmutable[classId] = owns;
            return owns;
        }

        private static bool MayOwnImmutable(NeoClient client, string memberId)
        {
            if (!client.TryGetMember(memberId, out Member? member))
                return true;
            if (member!.Storage == NeoMemberStorage.Immutable)
                return true;
            return member switch
            {
                ListMember list => MayOwnImmutable(client, list.entryMemberId),
                DictionaryMember dictionary => dictionary.keyMemberId is string keyId && MayOwnImmutable(client, keyId)
                    || MayOwnImmutable(client, dictionary.entryMemberId),
                _ => member.kind is MemberKind.Class or MemberKind.Interface or MemberKind.Generic,
            };
        }

        private static void ReclaimFailedConstruction(
            NeoClient client,
            string rootValueId,
            NeoScript.NSGetterEvaluator.Context ctx)
        {
            IReadOnlyCollection<string> removed =
                client.RemoveTemporaryWritableValueGraph(
                    NeoValueOwnership.Session,
                    rootValueId);
            if (removed.Count == 0)
                return;
            client.DisposeWrappersTouchingRows(removed);
            NeoScript.NSGetterEvaluator.EvictCachedRows(
                ctx,
                NeoValueOwnership.Session,
                removed);
        }

        /// <summary>
        /// The values the constructor body binds: the supplied values, with
        /// each omitted slot filled from a copy so the omission stays visible
        /// to the provenance the construction records.
        /// </summary>
        private static object?[] FillDeclaredArguments(
            NeoResolvedDeclaredConstructor resolved,
            object?[] argumentValues)
        {
            ConstructorRecord? record = resolved.link.record;
            if (record is null)
                return Array.Empty<object?>();
            object?[]? filled = null;
            for (int i = 0; i < argumentValues.Length; i++)
            {
                FunctionArgumentTypeInfo argument = record.argumentTypes[i];
                bool isOut = argumentValues[i] is NeoScript.NeoOutReference;
                if (isOut != (argument.mode == NeoParameterModeKind.Out))
                    throw new NeoScript.NSGetterRuntimeError($"Constructor '{record.id}' parameter '{argument.name}' {(argument.mode == NeoParameterModeKind.Out ? "requires" : "does not accept")} an out argument.");
                if (!ReferenceEquals(argumentValues[i], OmittedArgument))
                {
                    if (argumentValues[i] is null)
                        ValidateNullConstructorArgument(resolved.client, resolved.genericEnv, record, argument);
                    continue;
                }
                // P65 §2.5 callee-side fill: an omitted name binds the
                // parameter's current stored default.
                // `AssertDeclaredArgumentNamesMatch` already rejected
                // omissions without one.
                if (!NeoParameterDefaults.HasDefault(argument))
                {
                    throw new InvalidOperationException(
                        $"Declared constructor '{record.id}' is missing a value for argument '{argument.name}'.");
                }
                filled ??= (object?[])argumentValues.Clone();
                filled[i] = InstanceParameterDefault(resolved.client, resolved.genericEnv, argument, $"Constructor '{record.id}'");
            }
            return filled ?? argumentValues;
        }

        // Called only for a passed null, never for a filled default.
        private static void ValidateNullConstructorArgument(
            NeoClient client,
            IReadOnlyDictionary<string, NeoGenericEnvEntry> genericEnv,
            ConstructorRecord record,
            FunctionArgumentTypeInfo parameter)
        {
            TypeInfo closed = NeoNSFunctionRuntime.ContainsGeneric(parameter)
                ? NeoNSFunctionRuntime.ResolveInvocationTypeInfo(client, parameter, genericEnv)
                : parameter;
            if (closed.required && closed.type != MemberKind.Null && !NeoTypeRules.IsValueKind(closed.type))
                throw NullConstructorArgument(client, record, parameter.name);
        }

        private static NeoScript.NSGetterRuntimeError NullConstructorArgument(
            NeoClient client, ConstructorRecord record, string parameter)
        {
            string name = client.classes[record.classId].name;
            return new NeoScript.NSGetterRuntimeError(
                $"Constructor '{name}' was passed null for non-nullable parameter '{parameter}'.",
                NeoScript.NeoErrorContract.NeoNullReferenceError);
        }

        private static object?[] EvaluateDeclaredBaseArguments(
            NeoClient client,
            IReadOnlyDictionary<string, NeoGenericEnvEntry> instanceEnv,
            NeoResolvedConstructorLink link,
            object?[] argumentValues,
            object? thisValue,
            NeoScript.NSGetterEvaluator.Context ctx)
        {
            ConstructorRecord? record = link.record;
            ConstructorRecord baseRecord = link.baseLink!.record!;
            var baseArguments = new object?[baseRecord.argumentTypes.Length];
            var boundBaseSlots = new bool[baseRecord.argumentTypes.Length];
            ConstructorBaseArgument[] declaredBaseArguments =
                record?.baseArguments ?? Array.Empty<ConstructorBaseArgument>();
            FunctionWithReturnType[] compiled =
                record?.compiledBaseArguments ?? Array.Empty<FunctionWithReturnType>();
            bool[]? baseTaint = NeoClient.MeasuresReads ? new bool[baseArguments.Length] : null;
            for (int i = 0; i < declaredBaseArguments.Length; i++)
            {
                boundBaseSlots[link.baseArgumentTargets[i]] = true;
                NeoClient.LocalTaint taint = baseTaint is null ? default : NeoClient.BeginLocalTaint();
                // Clauses that read `this` run after member initialization.
                // Other clauses also provide the base initializer's arguments.
                baseArguments[link.baseArgumentTargets[i]] = ExecuteConstructorBody(
                    client,
                    compiled[i],
                    argumentValues,
                    thisValue,
                    ctx,
                    expectValue: true,
                    "Base argument",
                    declaredBaseArguments[i].name,
                    record!.id);
                if (baseTaint is not null)
                    baseTaint[link.baseArgumentTargets[i]] = NeoClient.EndValueTaint(taint);
                if (baseArguments[link.baseArgumentTargets[i]] is null)
                    ValidateNullConstructorArgument(client, instanceEnv, baseRecord, baseRecord.argumentTypes[link.baseArgumentTargets[i]]);
            }
            if (baseTaint is not null)
                NeoClient.NoteArgumentTaint(baseArguments, baseTaint);
            // P65 §2.5 callee-side fill, same as a direct constructor
            // call: the base overload's own current default completes each
            // omitted slot. Base resolution already required every
            // unbound slot to be defaulted, so a bare slot here is stale
            // IR rather than a tolerable absence.
            for (int i = 0; i < baseRecord.argumentTypes.Length; i++)
            {
                if (boundBaseSlots[i])
                    continue;
                FunctionArgumentTypeInfo baseParameter =
                    baseRecord.argumentTypes[i];
                if (!NeoParameterDefaults.HasDefault(baseParameter))
                {
                    throw new InvalidOperationException(
                        $"Constructor call binds no argument for base parameter '{baseParameter.name}' of constructor '{baseRecord.id}'. Regenerate the NeoScript IR from the current schema.");
                }
                baseArguments[i] = InstanceParameterDefault(client, instanceEnv, baseParameter, $"Constructor '{baseRecord.id}'");
            }
            return baseArguments;
        }

        /// <summary>
        /// A constructor parameter's default, a <c>= default</c> one closed
        /// through the bindings of the instance under construction (P127 §4.1).
        /// </summary>
        private static object? InstanceParameterDefault(
            NeoClient client,
            IReadOnlyDictionary<string, NeoGenericEnvEntry> instanceEnv,
            FunctionArgumentTypeInfo parameter,
            string subject)
        {
            TypeInfo frameType = NeoNSFunctionRuntime.ContainsGeneric(parameter)
                ? NeoNSFunctionRuntime.ResolveInvocationTypeInfo(client, parameter, instanceEnv)
                : parameter;
            return NeoScript.NSGetterEvaluator.ParameterDefault(client, parameter, frameType, subject);
        }

        private static void RunDeclaredConstructorChain(
            NeoClient client,
            NeoResolvedDeclaredConstructor resolved,
            NeoResolvedConstructorLink link,
            object?[] argumentValues,
            object? thisValue,
            string? rootValueId,
            NeoScript.NSGetterEvaluator.Context ctx,
            ConstructorChainArguments initializerArguments,
            int depth)
        {
            if (depth == 0)
                client.CountConstructorRun(resolved.classTypeInfo.classId);
            if (link.baseLink is not null)
            {
                object?[] baseArguments = initializerArguments.At(depth + 1)
                    ?? EvaluateDeclaredBaseArguments(client, resolved.genericEnv, link, argumentValues, thisValue, ctx);
                RunDeclaredConstructorChain(
                    client,
                    resolved,
                    link.baseLink,
                    baseArguments,
                    thisValue,
                    rootValueId,
                    ctx,
                    initializerArguments,
                    depth + 1);
            }

            ConstructorRecord? record = link.record;
            if (record is null)
                return;

            // P49 §1.5 — the base clause's initializer block, applied once the
            // base has run and before this constructor's own body, so the body
            // and then the call site can still refine an inherited member. It
            // is applied even when the clause passed no arguments: settling the
            // base's members directly is the shape a base that declares no
            // constructor at all is reached through.
            ApplyBaseInitializerFields(
                client,
                resolved,
                record,
                argumentValues,
                thisValue,
                rootValueId,
                ctx);

            ExecuteConstructorBody(
                client,
                record.action,
                argumentValues,
                thisValue,
                ctx,
                expectValue: false,
                "Constructor",
                null,
                record.id,
                record.argumentTypes);
        }

        /// <summary>
        /// Evaluates one base clause's initializer block in the declaring
        /// constructor's parameter scope and writes it through the same path as
        /// the call-site block, so a base clause replacing an inherited member
        /// unlinks the displaced child exactly as any other assignment does.
        /// </summary>
        private static void ApplyBaseInitializerFields(
            NeoClient client,
            NeoResolvedDeclaredConstructor resolved,
            ConstructorRecord record,
            object?[] argumentValues,
            object? thisValue,
            string? rootValueId,
            NeoScript.NSGetterEvaluator.Context ctx)
        {
            ConstructorBaseInitializerField[] baseInitializerFields =
                record.baseInitializerFields
                ?? Array.Empty<ConstructorBaseInitializerField>();
            if (baseInitializerFields.Length == 0)
                return;
            FunctionWithReturnType[] compiled =
                record.compiledBaseInitializerFields
                ?? Array.Empty<FunctionWithReturnType>();
            var fields = new List<RuntimeConstructorField>(
                baseInitializerFields.Length);
            for (int i = 0; i < baseInitializerFields.Length; i++)
            {
                ConstructorBaseInitializerField field = baseInitializerFields[i];
                Member member = resolved.membersBySchemaKey[field.name];
                fields.Add(new RuntimeConstructorField
                {
                    schemaKey = field.name,
                    memberId = member.id,
                    value = ExecuteConstructorBody(
                        client,
                        compiled[i],
                        argumentValues,
                        thisValue,
                        ctx,
                        expectValue: true,
                        "Base initializer field",
                        field.name,
                        record.id),
                });
            }
            if (thisValue is NeoScript.NeoScriptObject detached)
            {
                ApplyDetachedConstructorFields(resolved, detached, fields, ctx);
                return;
            }
            ApplyDeclaredConstructorFields(
                client,
                resolved,
                rootValueId!,
                fields,
                ctx);
        }

        /// <summary>
        /// Names a constructor body in its errors; formatted only when one is
        /// raised, so a construction allocates no message.
        /// </summary>
        // Built only for an error: a struct of the parts, made on every
        // construction, paid a write barrier per part.
        private static string ConstructorBodySubject(string kind, string? name, string constructorId) =>
            name is null
                ? $"{kind} '{constructorId}'"
                : $"{kind} '{name}' of constructor '{constructorId}'";

        private static string[] constructorArgumentNames = Array.Empty<string>();

        /// <summary>The <c>__arg_N__</c> binding a compiled constructor body reads argument N through.</summary>
        private static string ConstructorArgumentName(int index)
        {
            string[] names = constructorArgumentNames;
            if (index >= names.Length)
            {
                var grown = new string[Math.Max(index + 1, names.Length * 2)];
                for (int i = 0; i < grown.Length; i++)
                    grown[i] = i < names.Length ? names[i] : $"__arg_{i}__";
                constructorArgumentNames = names = grown;
            }
            return names[index];
        }

        /// <summary>
        /// True when a body's parameters are the <c>__this__</c>,
        /// <c>__root__</c>, <c>__arg_N__</c> envelope in order, so its
        /// arguments bind by position.
        /// </summary>
        private static bool IsConstructorEnvelope(Variable[] parameters)
        {
            if (parameters.Length < 2 || parameters[0].id != "__this__" || parameters[1].id != "__root__")
                return false;
            for (int i = 2; i < parameters.Length; i++)
            {
                if (parameters[i].id != ConstructorArgumentName(i - 2))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Runs a compiled constructor, base argument, or base initializer
        /// body the way an immediate NSFunction runs: a pooled scope over the
        /// body's slot layout, and the caller's context with <c>this</c>
        /// swapped in place for the synchronous frame.
        /// </summary>
        private static object? ExecuteConstructorBody(
            NeoClient client,
            FunctionWithReturnType body,
            object?[] argumentValues,
            object? thisValue,
            NeoScript.NSGetterEvaluator.Context ctx,
            bool expectValue,
            string subjectKind,
            string? subjectName,
            string constructorId,
            FunctionArgumentTypeInfo[]? collectionParameters = null)
        {
            NeoScript.NeoScriptScopeLayout layout = body.scopeLayout ??= new NeoScript.NeoScriptScopeLayout(body);
            NeoScript.NeoScriptScope scope = layout.RentScope();
            Variable[]? parameters = body.parameters;
            if (parameters?.Length == argumentValues.Length + 2
                && (layout.constructorEnvelope ??= IsConstructorEnvelope(parameters)))
            {
                // The full envelope binds by position, as a function call's does.
                scope.SetParameter(0, thisValue);
                scope.SetParameter(1, ctx.rootValue);
                for (int i = 0; i < argumentValues.Length; i++)
                    scope.SetParameter(i + 2, argumentValues[i]);
            }
            else
            {
                scope.SetLocal("__this__", thisValue);
                scope.SetLocal("__root__", ctx.rootValue);
                for (int i = 0; i < argumentValues.Length; i++)
                    scope.SetLocal(ConstructorArgumentName(i), argumentValues[i]);
            }
            bool envelope = layout.constructorEnvelope == true && parameters?.Length == argumentValues.Length + 2;
            using var parameterTaint = NeoClient.MeasuresReads
                ? NeoClient.BindParameterTaint(argumentValues, i => envelope ? parameters![i + 2].id : ConstructorArgumentName(i))
                : default;
            NeoScriptExecutionOptions options = NeoScriptExecutionOptions.ForImmediate(client);
            int frame = ctx.EnterThis(thisValue);
            ctx.constructorBody = true;
            // Writable-context spec §7: an assignment in this body's own frame
            // stores its own copy of a collection argument.
            ctx.constructorArguments = NeoScript.NSGetterEvaluator.ConstructorCollectionArguments(collectionParameters, argumentValues);
            bool completed = false;
            try
            {
                NeoScriptExecutor.PrepareFunctionContext(ctx, options, frame);
                NeoScriptExecutionResult result = NeoScriptExecutor.Execute(
                    client,
                    body,
                    scope,
                    ctx,
                    options);
                if (result.IsPaused)
                {
                    throw new InvalidOperationException(
                        $"{ConstructorBodySubject(subjectKind, subjectName, constructorId)} suspended on deferred Function '{result.SuspendedMemberId}'. A constructor cannot await.");
                }
                completed = true;
                if (expectValue && !result.Returned)
                {
                    throw new InvalidOperationException(
                        $"{ConstructorBodySubject(subjectKind, subjectName, constructorId)} ended without a return statement.");
                }
                return result.ReturnValue;
            }
            finally
            {
                ctx.ExitFunction(frame);
                if (completed)
                    layout.ReturnScope(scope, client);
                else
                    layout.AbandonScope(scope);
            }
        }

        /// <summary>
        /// P43 §6.1 step 4 — applies the call-site initializer block through the
        /// same write path a <c>this.X = …</c> assignment inside a body uses, so
        /// a replaced child is unlinked and an attached class value is imported
        /// exactly as it would be anywhere else.
        ///
        /// <para>A null here is an <b>explicit</b> assignment, not an omitted
        /// argument. These fields are the call site's initializer block
        /// (<c>new Foo() { Bar = null }</c>), where the author wrote the null;
        /// the "null means omit this optional parameter" sentinel belongs only
        /// to the generated-C#/schema-derived factory path, whose fields are
        /// positional parameters. So an explicit null clears an optional member
        /// and is an error on a required one.</para>
        /// </summary>
        private static void ApplyDeclaredConstructorFields(
            NeoClient client,
            NeoResolvedDeclaredConstructor resolved,
            string rootValueId,
            IReadOnlyList<RuntimeConstructorField> fields,
            NeoScript.NSGetterEvaluator.Context ctx)
        {
            MaterializeDeclaredConstructorFieldPayloads(
                client,
                resolved,
                fields,
                ctx);
            for (int fieldIndex = 0; fieldIndex < fields.Count; fieldIndex++)
            {
                RuntimeConstructorField field = fields[fieldIndex];
                Member member = resolved.membersBySchemaKey[field.schemaKey];
                if (!client.TryGetConstructedRow(
                        rootValueId,
                        out ObjectMemberValue? root,
                        out NeoValueOwnership ownership))
                {
                    throw new InvalidOperationException(
                        $"Constructor field '{field.schemaKey}' on '{resolved.schemaClass.name}' has no root row '{rootValueId}' to write.");
                }
                if (NeoInterfaceDispatch.Of(client).ClassAccessor(resolved.schemaClass.id, field.memberId, "set") is NSPropertyMember property)
                {
                    var receiver = NeoScript.NSGetterEvaluator.UnwrapRow(root, ctx, ownership);
                    NeoScript.NSGetterEvaluator.WriteClassProperty(property, receiver!, field.value, ctx);
                    continue;
                }
                if (field.value is null && member.Requirement == NeoMemberRequirementKind.Required)
                {
                    throw new InvalidOperationException(
                        $"Constructor field '{field.schemaKey}' on '{resolved.schemaClass.name}' is required and cannot be null.");
                }
                NeoClient.ChargeNextWrite(field.readMutable);
                NeoScriptExecutor.WriteConstructedClassMember(
                    client,
                    rootValueId,
                    field.schemaKey,
                    member,
                    ownership,
                    field.value,
                    ctx);
                NeoClient.ChargeNextWrite(false);
            }
        }

        /// <summary>Whether a required slot refuses a null row. A type parameter's initializer, such as `default` under a reference binding, may leave null (P127 §4.2).</summary>
        private static bool RefusesNullRow(NeoClient client, Member member, MemberValue row) =>
            member.Requirement == NeoMemberRequirementKind.Required
            && IsNullStoredValue(row)
            && (InitializerOf(member) is null || !DeclaresTypeParameter(client, member));

        /// <summary>
        /// P127 §4.1. Whether an initializer's tuple element holds `default(T)`: the element
        /// is typed by a type parameter, or the whole tuple is a type argument.
        /// </summary>
        private static bool HoldsTypeArgumentDefault(NeoClient client, Member tuple, Member declaredElement) =>
            declaredElement is GenericMember || DeclaresTypeParameter(client, tuple);

        /// <summary>Whether <paramref name="member"/> is declared as a type parameter, before or after its binding is substituted.</summary>
        private static bool DeclaresTypeParameter(NeoClient client, Member member) =>
            member is GenericMember
            || (client.TryGetMember(member.id, out Member? declared) && declared is GenericMember);

        /// <summary>
        /// Completeness is asserted on the FINISHED instance because a declared
        /// constructor's body and its call site both write after the graph is
        /// prepared (see the comment in
        /// <see cref="ValidateConstructedClassRow"/>).
        /// </summary>
        private static void AssertDeclaredConstructorRootIsComplete(
            NeoClient client,
            NeoResolvedDeclaredConstructor resolved,
            string rootValueId)
        {
            if (!client.TryGetConstructedRow(
                    rootValueId,
                    out ObjectMemberValue? root,
                    out _)
                || root.value is null)
            {
                throw new InvalidOperationException(
                    $"Declared constructor for '{resolved.classTypeInfo.classId}' left no readable root row.");
            }
            // P75 replay parity: a replayed sparse instance's required members
            // may be supplied by its MATERIALIZED rows in the overlay rather
            // than by construction — the web's replay omits them the same way,
            // and the server-side collapse verifier proved merged
            // completeness.
            if (client.IsReplayingVirtualInstance)
                return;
            foreach (var (entry, member) in resolved.metadata.classPlan.stored)
            {
                if (member.Requirement != NeoMemberRequirementKind.Required)
                    continue;
                if (root.value.TryGetValue(entry.schemaKey, out var fieldId))
                {
                    if (!client.TryGetConstructedRow(fieldId, out MemberValue? field, out _))
                    {
                        throw new InvalidOperationException(
                            $"Declared constructor for '{resolved.schemaClass.name}' left required member '{entry.schemaKey}'/'{entry.memberId}' pointing at missing value '{fieldId}'.");
                    }
                    if (RefusesNullRow(client, member, field!))
                    {
                        throw new InvalidOperationException(
                            $"Declared constructor for '{resolved.schemaClass.name}' left required member '{entry.schemaKey}'/'{entry.memberId}' null.");
                    }
                    continue;
                }
                // An instance no stage wrote reads the constant's shared value.
                if (IsConstantMember(client, member))
                    continue;
                if (member.Storage == NeoMemberStorage.Immutable)
                {
                    throw new InvalidOperationException(
                        $"Cannot construct '{resolved.schemaClass.name}' at runtime: Immutable member '{entry.schemaKey}'/'{entry.memberId}' is required and has no initializer.");
                }
                throw new InvalidOperationException(
                    $"Declared constructor for '{resolved.schemaClass.name}' left required member '{entry.schemaKey}'/'{entry.memberId}' unset. Assign it in the constructor body, give it a default, or pass it at the call site.");
            }
        }

        /// <summary>
        /// P43 §8 — the seam generated C# constructors call. A null
        /// <paramref name="constructorId"/> is the implicit <c>new()</c>:
        /// no body of its own. A class without declared constructors still
        /// calls its base constructor before applying the supplied fields.
        /// </summary>
        public static NeoMemberClassWritable EvaluateDeclaredConstructor(
            NeoClient client,
            string classId,
            string? constructorId,
            NeoDeclaredConstructorArgument[] arguments)
        {
            return EvaluateDeclaredConstructor(
                client,
                classId,
                constructorId,
                arguments,
                Array.Empty<NeoGeneratedConstructorValue>());
        }

        internal static RuntimeConstructedClassValue MaterializeStoredClassMemberDefault(
            NeoClient client,
            ClassMember placementMember,
            ObjectMemberValue storedRoot,
            IReadOnlyDictionary<string, TypeBinding>? rootStamp,
            bool declarationOnly = false)
        {
            using var listenerCapture = client.BeginConstructionListeners(onlyIfNeeded: true);
            if (placementMember.defaultValue?.value is null)
            {
                throw new InvalidOperationException(
                    $"Stored instance '{storedRoot.id}' has no authored Class default to replay.");
            }
            string classId = placementMember.RowClassId(placementMember.defaultValue.classId);
            IReadOnlyDictionary<string, TypeBinding>? classArguments =
                client.SlotClassArguments(placementMember, classId, rootStamp);
            // The placement reads its arguments in its owner's environment.
            IReadOnlyDictionary<string, NeoGenericEnvEntry> genericEnv = classArguments is null
                ? ResolveRuntimeInstanceEnv(client, classId, null)
                : NeoGenericResolution.SlotRowEnv(
                    client,
                    placementMember,
                    placementMember.ownerEnvironment,
                    rootStamp,
                    classId);
            RuntimeClassPlan classPlan = ResolveRuntimeClassPlan(
                client,
                classId,
                genericEnv,
                classArguments);
            var scope = new NeoConstructionScope(client, null);
            NeoTimestamp nowIso = NeoTimestamp.Now();
            var rows = new List<MemberValue>();
            var clonedIds = new Dictionary<string, string>(StringComparer.Ordinal);
            Dictionary<string, string> provided = CloneDefaultClassChildren(
                client,
                placementMember,
                placementMember.defaultValue.value,
                classPlan,
                rows,
                nowIso,
                scope,
                classId,
                clonedIds);
            scope.ReplayDefaultRoot = true;
            RuntimeConstructedClassValue constructed =
                CreateWritableClassValueDataCore(
                    client,
                    classId,
                    provided,
                    rows,
                    scope,
                    requireCompleteRoot: !declarationOnly,
                    trustedRuntimeRows: true,
                    trustedRootPlan: classPlan,
                    declarationRoot: declarationOnly ? (storedRoot, storedRoot.id == placementMember.valueId) : null,
                    // The Session root is ownerless, so it stores the type
                    // the stored root's placement closed (P127 §12.1).
                    genericBindings: storedRoot.genericBindings is null
                        ? ConstructedRootGenericBindings(client, classId, genericEnv)
                        : new Dictionary<string, TypeBinding>(
                            storedRoot.genericBindings,
                            StringComparer.Ordinal));
            client.CaptureClonedListenerDefaults(clonedIds, placementMember, constructed.value);
            client.CaptureAuthoredListenerDefaults(placementMember.defaultValue.changeListeners, placementMember.defaultValue.changeListenerEndpoints, clonedIds, placementMember, constructed.value);
            listenerCapture?.Complete(constructed.value.id);
            return constructed;
        }

        /// <summary>
        /// P75 stored-replay seam. The row's immutable generic stamp closes an
        /// otherwise open or forwarding placement before constructor metadata,
        /// arguments, defaults, or bodies are evaluated.
        /// </summary>
        internal static RuntimeConstructedClassValue EvaluateStoredDeclaredConstructor(
            NeoClient client,
            string classId,
            string? constructorId,
            NeoDeclaredConstructorArgument[] arguments,
            IReadOnlyDictionary<string, TypeBinding>? classArguments,
            IReadOnlyDictionary<string, TypeBinding>? storedGenericBindings,
            IReadOnlyDictionary<string, JToken?>? replayedArguments = null)
        {
            return EvaluateDeclaredConstructorCore(
                client,
                classId,
                constructorId,
                arguments,
                Array.Empty<NeoGeneratedConstructorValue>(),
                classArguments,
                storedGenericBindings,
                out _,
                replayStoredInstance: true,
                replayedArguments);
        }

        /// <summary>
        /// P49 §4.4 — the seam a generated C# constructor calls when its class
        /// carries members the declared parameters do not cover: the declared
        /// parameters by name in <paramref name="arguments"/>, and the
        /// remaining optional members as the call-site initializer block in
        /// <paramref name="suppliedValues"/>. The block is step 4, so a member
        /// supplied here refines whatever the initializers and the body wrote
        /// (§2.5).
        ///
        /// <para>A null in <paramref name="suppliedValues"/> means the caller
        /// omitted that optional parameter — it matches the generated
        /// <c>= null</c> default and is dropped rather than written, exactly as
        /// in <see cref="CreateWritableClassValue"/>. That is the opposite of a
        /// null in a NeoScript initializer block, where the author wrote the
        /// null and it clears the member.</para>
        /// </summary>
        public static NeoMemberClassWritable EvaluateDeclaredConstructor(
            NeoClient client,
            string classId,
            string? constructorId,
            NeoDeclaredConstructorArgument[] arguments,
            NeoGeneratedConstructorValue[] suppliedValues)
        {
            RuntimeConstructedClassValue constructed = EvaluateDeclaredConstructorCore(
                client,
                classId,
                constructorId,
                arguments,
                suppliedValues,
                classArguments: null,
                storedGenericBindings: null,
                out var ctx);
            return WrapConstructedClassValue(client, constructed, ctx);
        }

        private static RuntimeConstructedClassValue EvaluateDeclaredConstructorCore(
            NeoClient client,
            string classId,
            string? constructorId,
            NeoDeclaredConstructorArgument[] arguments,
            NeoGeneratedConstructorValue[] suppliedValues,
            IReadOnlyDictionary<string, TypeBinding>? classArguments,
            IReadOnlyDictionary<string, TypeBinding>? storedGenericBindings,
            out NeoScript.NSGetterEvaluator.Context ctx,
            bool replayStoredInstance = false,
            IReadOnlyDictionary<string, JToken?>? replayedArguments = null)
        {
            if (client is null)
                throw new ArgumentNullException(nameof(client));
            if (classId is null)
                throw new ArgumentNullException(nameof(classId));
            arguments ??= Array.Empty<NeoDeclaredConstructorArgument>();
            suppliedValues ??= Array.Empty<NeoGeneratedConstructorValue>();

            var classTypeInfo = new ClassTypeInfo
            {
                type = MemberKind.Class,
                required = true,
                classId = classId,
            };
            var argumentNames = new List<string>(arguments.Length);
            foreach (NeoDeclaredConstructorArgument argument in arguments)
            {
                if (argument is null)
                {
                    throw new ArgumentException(
                        "Generated constructor arguments cannot contain null descriptors.",
                        nameof(arguments));
                }
                argumentNames.Add(argument.name);
            }
            // Resolved against the FULL supplied set so a stale generated field
            // is rejected before anything is published; the omit rule is
            // applied only once the members are known.
            List<RuntimeConstructorField> fields = BuildGeneratedConstructorFields(
                suppliedValues,
                nameof(suppliedValues));

            NeoResolvedDeclaredConstructor resolved = replayStoredInstance
                && fields.Count == 0
                && classArguments is null
                && storedGenericBindings is null
                && classTypeInfo.typeArguments is null
                    ? ResolveStoredReplayConstructor(client, classTypeInfo, constructorId, argumentNames)
                    : ResolveDeclaredConstructor(
                        client,
                        classTypeInfo,
                        constructorId,
                        argumentNames,
                        fields,
                        classArguments,
                        storedGenericBindings,
                        replayStoredInstance);

            ctx = new NeoScript.NSGetterEvaluator.Context(
                client,
                null,
                null,
                valueOwnership: NeoValueOwnership.Session);
            // A replay drops its context with its root. Its frames have all
            // exited by then, so a load's next root can run on the same stack.
            if (replayStoredInstance && client.ReplayFrameFamily is { } family)
                ctx.ShareFrames(family);
            // No frame has seen the new context, so its root binds in place.
            ctx.BindRoot(NeoScriptValueMarshaller.ResolveRoot(client, ctx));

            object?[] argumentValues = resolved.NewArgumentValues();
            for (int i = 0; i < arguments.Length; i++)
            {
                argumentValues[resolved.argumentPositions[i]] = MarshalDeclaredConstructorArgument(
                    client,
                    resolved,
                    arguments[i],
                    ctx);
            }

            List<RuntimeConstructorField> callSiteFields =
                OmitUnsuppliedOptionalFields(fields, resolved.membersBySchemaKey);
            return ConstructDeclaredClassValueData(
                resolved,
                argumentValues,
                callSiteFields,
                ctx,
                replayDefaultRoot: replayStoredInstance,
                replayedArguments: replayedArguments);
        }

        /// <summary>
        /// <see cref="ResolveDeclaredConstructor"/> for a stored replay that
        /// supplies no fields, class arguments, stamp or type arguments. That
        /// resolution reads only the schema and the class shape in the key,
        /// so a hit reuses it with the caller's own class type info.
        /// </summary>
        private static NeoResolvedDeclaredConstructor ResolveStoredReplayConstructor(
            NeoClient client,
            ClassTypeInfo classTypeInfo,
            string? constructorId,
            List<string> argumentNames)
        {
            ConstructorSchemaCache cache = ConstructorSchemaCaches.GetOrCreateValue(client);
            var key = (classTypeInfo.classId, classTypeInfo.type, classTypeInfo.required, constructorId);
            NeoResolvedDeclaredConstructor? hit = null;
            lock (cache.gate)
            {
                if (cache.storedReplayConstructors.TryGetValue(key, out var cached)
                    && SameArgumentNames(cached.argumentNames, argumentNames))
                {
                    hit = cached.resolved;
                }
            }
            if (hit is not null)
            {
                return new NeoResolvedDeclaredConstructor
                {
                    client = hit.client,
                    classTypeInfo = classTypeInfo,
                    schemaClass = hit.schemaClass,
                    link = hit.link,
                    membersBySchemaKey = hit.membersBySchemaKey,
                    metadata = hit.metadata,
                    genericEnv = hit.genericEnv,
                    storedGenericBindings = null,
                    argumentPositions = hit.argumentPositions,
                };
            }
            NeoResolvedDeclaredConstructor resolved = ResolveDeclaredConstructor(
                client,
                classTypeInfo,
                constructorId,
                argumentNames,
                Array.Empty<RuntimeConstructorField>(),
                classArguments: null,
                storedGenericBindings: null,
                replayStoredInstance: true);
            lock (cache.gate)
                cache.storedReplayConstructors[key] = (argumentNames.ToArray(), resolved);
            return resolved;
        }

        private static bool SameArgumentNames(string[] cached, List<string> argumentNames)
        {
            if (cached.Length != argumentNames.Count)
                return false;
            for (int index = 0; index < cached.Length; index++)
            {
                if (!string.Equals(cached[index], argumentNames[index], StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Converts declared-constructor initializer fields into values
        /// <see cref="ApplyDeclaredConstructorFields"/> can write.
        ///
        /// <para>The write path directly understands scalars and Class
        /// references, but enums, lookups, files, and collections require
        /// stored payloads such as option ids, file records, and entry rows.
        /// Computing them here through the same
        /// <see cref="ComputeRuntimeConstructorPayload"/> the member-wise
        /// factory uses keeps NeoScript and generated-C# call sites on the same
        /// materialization path.</para>
        ///
        /// <para>Class-typed members are deliberately left alone: the write
        /// target already routes a Class value through the ordinary import
        /// funnel, which is the same rule
        /// <see cref="PrepareConstructedGraph"/> applies on the factory path.
        /// Class values nested <i>inside</i> a supplied collection have no such
        /// target, so they are imported here — otherwise the entry row would be
        /// referenced by a second owner without ever being adopted.</para>
        /// </summary>
        public static object? ReadTupleValue(NeoMemberTuple node) => node.ReadTuple();

        /// <summary>Serializes one whole collection for an optional generated property.</summary>
        public static NeoValueWritePayload CollectionValue(NeoClient client, NeoMember target, object? value)
        {
            if (value is null)
                return NeoValueWritePayload.FromValue(null);
            if (value is INeoCollectionView { CollectionNode: { } source } view)
            {
                if (view.CollectionClient != client)
                    throw new InvalidOperationException("Cannot assign a collection from another Neo client.");
                if (source.value is not null && target.member is ListMember or DictionaryMember
                    && source.member.kind == target.member.kind)
                    return NeoValueWritePayload.FromValue(client.CopyCollectionPayload(source, target.ownership));
            }
            var rows = new List<MemberValue>();
            var env = (target.parent as NeoMemberClass)?.GenericEnv ?? target.member.ownerEnvironment ?? NeoGenericResolution.EmptyEnv;
            object? payload = ComputeRuntimeConstructorPayload(client, target.member, value, rows, NeoTimestamp.Now(),
                item => GeneratedValueReference(client, item), env, target.member.name, scope: null);
            return NeoValueWritePayload.FromValue(CallSiteWritePayload(payload, rows));
        }

        public static NeoValueWritePayload TupleValue(NeoClient client, NeoMember node, object? value)
        {
            Member member = node.member is TupleMember ? node.member
                : client.TryResolveCollectionEntryMember(node.member, node.value)
                    ?? throw new InvalidOperationException("Tuple serialization requires a tuple slot.");
            if (member is not TupleMember)
                throw new InvalidOperationException("Tuple serialization received a non-tuple slot.");
            var rows = new List<MemberValue>();
            var row = node.value;
            IReadOnlyDictionary<string, NeoGenericEnvEntry> env;
            // The node's row reads its stamp as its own member, a set's or a tuple's.
            if (NeoTypeSources.EntryStamp(client, row, node.member) is { } stamp)
                env = NeoGenericResolution.EnvFromStamp(client, stamp);
            else if (node.parent is NeoMemberClass parentClass)
                env = parentClass.GenericEnv;
            else
                env = NeoGenericResolution.CollectionEntryEnv(client, node.member, row, row is null)
                    ?? NeoGenericResolution.EmptyEnv;
            var context = client.RentDirectFunctionContext(node.ownership);
            try
            {
                object? payload = ComputeRuntimeConstructorPayload(client, member, value, rows, NeoTimestamp.Now(),
                    item => NeoScript.NSGetterEvaluator.ConstructorReferenceOf(item, context), env, member.name, scope: null);
                return NeoValueWritePayload.FromValue(CallSiteWritePayload(payload, rows));
            }
            finally { client.ReturnDirectFunctionContext(context, null); }
        }

        // Collection entries and boxed collections adopt their aggregate identities.
        // Other field and constructor writes retain their existing semantics.
        internal sealed class CollectionInsertion
        {
            internal readonly NeoWritePlan? plan;
            internal readonly NeoScript.NSGetterEvaluator.Context context;
            internal readonly string? boxedRefusal;
            private readonly List<Action> pending = new();
            internal readonly NeoValueOwnership ownership;
            private readonly HashSet<object> fresh = new(NeoScript.NSGetterEvaluator.ReferenceEqualityComparer.Instance);
            private readonly Dictionary<object, string> boxes = new(NeoScript.NSGetterEvaluator.ReferenceEqualityComparer.Instance);
            private readonly bool trackCollections;
            // A whole collection assignment's: an entry of the collection it
            // replaces in place stays its entry, and a local collection it
            // holds twice is copied into each position.
            private readonly bool assignment;
            private readonly string? replacing;
            private readonly CollectionInsertion root;
            private HashSet<object>? copiedToMultipleRows;
            private string? firstClass;
            private HashSet<string>? classes;

            internal void ClaimClass(string id)
            {
                // Constructed graphs validate the full ownership tree before publication.
                if (plan is null)
                    return;
                // The common single-class write needs no set or buckets.
                if (root.firstClass is null)
                    root.firstClass = id;
                else if (id == root.firstClass || !(root.classes ??= new(StringComparer.Ordinal)).Add(id))
                    throw new NeoScript.NSGetterRuntimeError("Class value is already owned by another entry. Use .Clone() to attach a separate value.");
            }

            internal CollectionInsertion(NeoWritePlan? plan, NeoScript.NSGetterEvaluator.Context context, NeoValueOwnership ownership, string? boxedRefusal = null, bool trackCollections = true, string? replacing = null)
                : this(plan, context, ownership, boxedRefusal, trackCollections, false, replacing)
            {
            }

            private CollectionInsertion(NeoWritePlan? plan, NeoScript.NSGetterEvaluator.Context context, NeoValueOwnership ownership,
                string? boxedRefusal, bool trackCollections, bool assignment, string? replacing)
            {
                root = this;
                this.assignment = assignment;
                this.replacing = replacing;
                this.trackCollections = trackCollections;
                this.plan = plan;
                this.context = context;
                this.ownership = ownership;
                this.boxedRefusal = boxedRefusal;
            }

            private CollectionInsertion(CollectionInsertion source, string refusal)
            {
                root = source.root;
                plan = source.plan;
                context = source.context;
                ownership = source.ownership;
                fresh = source.fresh;
                boxes = source.boxes;
                trackCollections = source.trackCollections;
                pending = source.pending;
                boxedRefusal = refusal;
            }

            /// <summary>Whether a whole assignment replaces the collection <see cref="Replacing"/>.</summary>
            internal bool ReplacesCollection => root.assignment;
            internal string? Replacing => root.replacing;

            /// <summary>Tracks the collections a whole assignment to a List or Dictionary slot holds; null for any other slot.</summary>
            internal static CollectionInsertion? Assignment(Member member, NeoWritePlan plan, NeoScript.NSGetterEvaluator.Context context,
                NeoValueOwnership ownership, string? replacing) =>
                member is ListMember or DictionaryMember ? new(plan, context, ownership, null, true, true, replacing) : null;

            internal CollectionInsertion ForBox(string refusal) => boxedRefusal is not null ? this : new CollectionInsertion(this, refusal);

            // A recursive aggregate write shares one memo for object references at every depth.
            internal bool TryBox(object value, [NotNullWhen(true)] out string? id) => boxes.TryGetValue(value, out id);
            internal void RememberBox(object value, string id) => boxes.Add(value, id);

            private bool Tracks(Member member) => boxedRefusal is not null ? IsCollectionMember(member) : trackCollections && member is ListMember or DictionaryMember;

            internal MemberValue? Destination(string? id)
            {
                if (id is null)
                    return null;
                if (plan is not null)
                    return plan.TryGet(ownership, id, out MemberValue? staged) ? staged : null;
                return context.client.TryGetValue(ownership, id, out MemberValue? row) ? row : null;
            }

            /// <summary>
            /// Whether <paramref name="value"/> is written into box row
            /// <paramref name="id"/>: it's the collection the row holds, or a
            /// tuple of the type it holds, whose elements are written in place.
            /// </summary>
            internal bool KeepsBoxRow(string id, object? value) =>
                value is NeoScript.NeoBox { Payload: { } contents } box
                && (NeoScript.NSGetterEvaluator.FindRowReference(contents, context) is { } held
                    ? held.valueId == id && held.ownership == ownership
                    : contents is NeoScript.RuntimeTuple && Equals(Destination(id)?.valueType, box.ValueType));

            /// <summary>The row a boxed collection or tuple keeps when the assignment replaces the collection that holds it.</summary>
            internal string? KeptBoxRow(object value) =>
                Replacing is not null && boxedRefusal is null && value is NeoScript.NeoBox box
                && NeoScript.NSGetterEvaluator.FindRowReference(IsBoxedCollection(context.client, box) ? box.Payload : box, context) is { } held
                && IsEntryOf(context.client, ownership, held.ownership, held.valueId, Replacing) ? held.valueId : null;

            /// <param name="ownerId">The row that will hold the value; null when the caller doesn't name it.</param>
            internal string? Existing(Member member, object? value, string? destinationId, string? ownerId)
            {
                if (!Tracks(member) || value is null
                    || NeoScript.NSGetterEvaluator.FindRowReference(value, context) is not { } reference)
                    return null;
                if (boxedRefusal is not null)
                {
                    if (reference.ownership == ownership
                        && (reference.valueId == destinationId || IsHeldByReplaced(reference.valueId)))
                    {
                        if (Replacing is not null && !fresh.Add(NeoScript.NSGetterEvaluator.SequenceCollectionIdentity(value)))
                            throw new NeoScript.NSGetterRuntimeError(boxedRefusal);
                        return reference.valueId;
                    }
                    // A box takes a collection another slot let go of, as a typed slot does.
                    if (plan is null || !context.client.TakesRetainedRoot(reference.ownership, reference.valueId, ownership))
                        throw new NeoScript.NSGetterRuntimeError(boxedRefusal);
                }
                else if (IsEntryOf(context.client, ownership, reference.ownership, reference.valueId, replacing))
                    return reference.valueId;
                string imported = NeoScriptExecutor.ImportClassValueReference(plan!, context.client, ownership, reference.valueId, context,
                    destinationParentId: ownerId);
                // Its row names the old owner until its new one is stored, so a
                // later use of the value stores that row first.
                Imported(value, movesRow: true);
                return imported;
            }

            /// <summary>Whether the assignment lets go of row <paramref name="id"/>: the collection it replaces holds it at some depth.</summary>
            private bool IsHeldByReplaced(string id)
            {
                if (Replacing is not { } replaced)
                    return false;
                NeoValueOwnership store = ownership;
                while (context.client.TryFindOwnedParent(store, id, out string? parent, out store) && store == ownership)
                {
                    if (parent == replaced)
                        return true;
                    id = parent;
                }
                return false;
            }

            // A boxed or List/Dictionary whole assignment copies a repeated local
            // collection into each position. No single row can back that local
            // after the copy, but the last copy owns it while its slot holds it.
            internal bool Reserve(Member member, object? value)
            {
                if (!Tracks(member) || value is null)
                    return true;
                object identity = NeoScript.NSGetterEvaluator.SequenceCollectionIdentity(value);
                if (!fresh.Add(identity))
                {
                    // A box an entry write inserts copies nothing.
                    if (boxedRefusal is null ? root.assignment : root.boxedRefusal is not null)
                    {
                        if ((root.copiedToMultipleRows ??= new(NeoScript.NSGetterEvaluator.ReferenceEqualityComparer.Instance)).Add(identity))
                            plan?.HeldBy?.DiscardCopiedCollectionAlias(identity);
                        return false;
                    }
                    throw new NeoScript.NSGetterRuntimeError("Collection value is already owned by another entry. Use .Clone() to attach a separate value.");
                }
                if (plan?.HeldBy?.HasPendingAttachment(identity) == true
                    || plan is not null && context.client.CopiedCollectionOwner(plan, identity) is { } copy
                        && !IsEntryOf(context.client, ownership, copy.ownership, copy.id, replacing))
                    throw new NeoScript.NSGetterRuntimeError(boxedRefusal ?? "Collection value is already owned by another entry. Use .Clone() to attach a separate value.");
                return true;
            }

            /// <summary>Records that <paramref name="value"/> was copied into row <paramref name="id"/>, if it was.</summary>
            internal void Copied(object? value, string id)
            {
                if (plan is null || value is null || root.copiedToMultipleRows is not { } copied)
                    return;
                object identity = NeoScript.NSGetterEvaluator.SequenceCollectionIdentity(value);
                if (copied.Contains(identity))
                    context.client.NoteCopiedCollection(identity, ownership, id);
            }

            internal void Imported(object value, bool movesRow = false)
            {
                if (plan?.HeldBy is not { } batch)
                    return;
                if (batch.HasPendingAttachment(value))
                    throw new NeoScript.NSGetterRuntimeError("Class value is already owned by another entry. Use .Clone() to attach a separate value.");
                batch.TrackAttachment(value, movesRow: movesRow);
                if (value is NeoScript.NeoScriptObject detached
                    && NeoScript.NSGetterEvaluator.ForwardDetached(detached, context) is { } record)
                    batch.TrackAttachment(record);
            }

            internal void Publish(Member member, object? value, MemberValue row)
            {
                if ((!Tracks(member) && value is not NeoScript.NeoBox) || value is null)
                    return;
                // The collection and its box are two handles on one stored row.
                // Pending mutations look up the payload by identity.
                object identity = value;
                if (value is NeoScript.NeoBox { Payload: { } contents } box
                    && context.client.TypeRules.Box(box.ValueType).Member is { } held && IsCollectionMember(held))
                {
                    member = held;
                    identity = contents;
                }
                // A later write in the batch can move the row to another store.
                void Bind(NeoValueOwnership store)
                {
                    if (root.copiedToMultipleRows is null || !root.copiedToMultipleRows.Contains(NeoScript.NSGetterEvaluator.SequenceCollectionIdentity(identity)))
                        BindAliases(value, member, row.id, store, context);
                }
                if (plan?.HeldBy is { } batch)
                    batch.TrackCollectionAttachment(value, row, member, ownership, context, Bind, identity);
                else if (plan is not null)
                    plan.AfterCommit(() => Bind(ownership));
                else
                    pending.Add(() => Bind(ownership));
            }

            internal static void BindAliases(object value, Member member, string id, NeoValueOwnership ownership,
                NeoScript.NSGetterEvaluator.Context context)
            {
                NeoScript.NSGetterEvaluator.BindInsertedCollection(value, member, id, ownership, context);
                if (value is NeoScript.NeoBox { Payload: { } contents } && IsCollectionMember(member))
                    NeoScript.NSGetterEvaluator.BindInsertedCollection(contents, member, id, ownership, context);
            }

            internal void Complete()
            {
                foreach (Action publish in pending)
                    publish();
            }
        }

        private readonly struct TupleAssignment
        {
            private readonly NeoWritePlan plan;
            private readonly NeoScript.NSGetterEvaluator.Context context;
            private readonly NeoValueOwnership ownership;
            private readonly string? destinationId;

            internal TupleAssignment(NeoWritePlan plan, NeoScript.NSGetterEvaluator.Context context,
                NeoValueOwnership ownership, string? destinationId)
            {
                this.plan = plan;
                this.context = context;
                this.ownership = ownership;
                this.destinationId = destinationId;
            }

            internal TupleAssignment Element(int index)
            {
                string? childId = destinationId is not null
                    && plan.Resolve(ownership, destinationId) is ArrayMemberValue { value: { } ids }
                    && index < ids.Length ? ids[index] : null;
                return new TupleAssignment(plan, context, ownership, childId);
            }

            internal string? DestinationId => destinationId;

            internal string? ExistingTupleId => destinationId is not null
                && plan.Resolve(ownership, destinationId) is ArrayMemberValue ? destinationId : null;

            internal MemberValue ReplaceTuple(MemberValue row, Member member)
            {
                var writePlan = plan;
                var ctx = context;
                var store = ownership;
                var replacement = (ArrayMemberValue)ctx.client.CloneRowForWrite(writePlan.Resolve(store, destinationId!)!);
                replacement.value = ((ArrayMemberValue)row).value;
                replacement.updatedAt = row.updatedAt;
                ctx.client.StageInPlaceReplacement(writePlan, store, replacement, member,
                    beforeRemovals: removed => NeoScript.NSGetterEvaluator.RetainRemovedOwnedAliases(writePlan, ctx, store, removed));
                return replacement;
            }

            internal NeoConstructorValueReference? Source(object? value) =>
                NeoScript.NSGetterEvaluator.ConstructorReferenceOf(value, context);

            internal NeoConstructorValueReference? Reference(object? value)
            {
                var source = NeoScript.NSGetterEvaluator.ConstructorReferenceOf(value, context);
                if (source is null)
                    return null;
                // A replayed class value returns to the slot the replay rebuilds (P75).
                string? destination = source.Value.ownership is NeoValueOwnership sourceOwnership
                    && context.client.IsReferenceOwnedByReplayingVirtualInstance(sourceOwnership, source.Value.valueId)
                        ? source.Value.valueId
                        : destinationId;
                string imported = NeoScriptExecutor.ImportClassValueReference(plan, context.client, ownership,
                    source.Value.valueId, context, destination);
                return new NeoConstructorValueReference(imported, ownership);
            }
        }

        /// <summary>Whether row <paramref name="valueId"/> is an entry of collection row <paramref name="collectionId"/> in <paramref name="ownership"/>.</summary>
        private static bool IsEntryOf(NeoClient client, NeoValueOwnership ownership, NeoValueOwnership? valueOwnership, string valueId, string? collectionId) =>
            collectionId is not null
            && valueOwnership == ownership
            && client.TryFindOwnedParent(ownership, valueId, out string? parent, out NeoValueOwnership parentOwnership)
            && parentOwnership == ownership
            && parent == collectionId;

        /// <summary>
        /// Whether a write over row <paramref name="replacedId"/> lets go of row
        /// <paramref name="valueId"/>: it's an entry of that row, or of a tuple it holds.
        /// </summary>
        private static bool IsReleasedBy(NeoClient client, NeoValueOwnership ownership, NeoValueOwnership? valueOwnership, string valueId, string? replacedId)
        {
            if (replacedId is null || valueOwnership != ownership)
                return false;
            string id = valueId;
            while (client.TryFindOwnedParent(ownership, id, out string? parent, out NeoValueOwnership parentOwnership)
                && parentOwnership == ownership)
            {
                if (parent == replacedId)
                    return true;
                if (!IsTupleRow(client, ownership, parent))
                    return false;
                id = parent;
            }
            return false;
        }

        private static bool IsTupleRow(NeoClient client, NeoValueOwnership ownership, string id)
        {
            if (!client.TryGetValue(ownership, id, out MemberValue? row) || row is not ArrayMemberValue)
                return false;
            if (row.valueType is { } held)
                return held.Head?.Type == MemberKind.Tuple;
            return client.TryInferMemberForValueId(id, out Member? member) && member is TupleMember;
        }

        /// <summary>
        /// The reference a collection entry stores for <paramref name="item"/>:
        /// a class value is imported as a field assignment imports it, adopted,
        /// copied or refused when another slot owns it.
        /// </summary>
        internal static NeoConstructorValueReference? ImportCollectionItem(
            NeoClient client, NeoValueOwnership ownership, object? item,
            NeoScript.NSGetterEvaluator.Context ctx, NeoWritePlan? plan, CollectionInsertion? insertion,
            string? currentDestinationValueId = null)
        {
            var reference = NeoScript.NSGetterEvaluator.ConstructorReferenceOf(item, ctx);
            if (reference is null)
                return null;
            // A replayed nested collection supplies source metadata for the copy.
            // It already belongs to this replay; importing it would claim another owner.
            bool collection = item is object?[] or NeoScript.RuntimeSet;
            bool replayed = reference.Value.ownership is NeoValueOwnership sourceOwnership
                && client.IsReferenceOwnedByReplayingVirtualInstance(sourceOwnership, reference.Value.valueId);
            if (replayed && collection)
                return reference;
            // So does a Class entry the replayed row's stored slots own, as
            // when a static's constructor copies its argument. The plan
            // names the store that holds the row.
            if (!collection && client.IsReplayingVirtualInstance)
            {
                NeoValueOwnership entryStore = plan is not null
                    && plan.TryGetOwnership(reference.Value.valueId, out NeoValueOwnership held) ? held : ownership;
                if (client.IsReferenceOwnedByReplayingVirtualInstance(entryStore, reference.Value.valueId))
                    return new NeoConstructorValueReference(reference.Value.valueId, entryStore);
            }
            // A Class value the collection this assignment replaces in place
            // holds stays under it, as when a constructor stores its
            // collection argument twice.
            if (IsReleasedBy(client, ownership, reference.Value.ownership, reference.Value.valueId, currentDestinationValueId))
                return reference;
            // A replayed class value returns to the slot the replay rebuilds (P75).
            string? destination = replayed ? reference.Value.valueId : null;
            string imported = plan is null
                ? NeoScriptExecutor.ImportClassValueReference(client, ownership, reference.Value.valueId, ctx, destination)
                : NeoScriptExecutor.ImportClassValueReference(plan, client, ownership, reference.Value.valueId, ctx, destination);
            if (item is not null)
                insertion?.Imported(item);
            return new NeoConstructorValueReference(imported, ownership);
        }

        /// <summary>Stages one new dictionary key in the same write plan as its value.</summary>
        internal static string MaterializeDictionaryKey(
            NeoWritePlan plan, NeoValueOwnership ownership, ObjectMemberValue row, DictionaryMember dictionary,
            object? key, NeoScript.NSGetterEvaluator.Context ctx)
        {
            NeoClient client = plan.Client;
            Member member = client.TryResolveDictionaryKeyMember(dictionary, row)
                ?? throw new InvalidOperationException($"Dictionary '{dictionary.id}' does not store key rows.");
            if (key is null)
                throw new InvalidOperationException($"Dictionary '{dictionary.name}' cannot contain a null key.");
            ownership = client.ChildOwnership(member, ownership);
            var env = NeoGenericResolution.RowEnv(client, row, dictionary);
            var insertion = new CollectionInsertion(plan, ctx, ownership);
            var rows = new List<MemberValue>();
            string id = MaterializeRuntimeConstructorValue(
                client, member, key, rows, NeoTimestamp.Now(),
                item => ImportCollectionItem(client, ownership, item, ctx, plan, insertion),
                env, $"{dictionary.name}.Key", scope: null, insertion: insertion,
                selections: new NeoScript.LocalCollectionSelections.Materialization(plan, ctx, ownership))
                ?? throw new InvalidOperationException($"Dictionary '{dictionary.name}' failed to materialize a key.");
            foreach (MemberValue child in rows)
                plan.Set(ownership, child);
            client.RestampAdoptedValue(plan, ownership, id, member, row);
            plan.AfterCommit(() => ctx.allocationTracker.RegisterConstructedParent(id, row.id));
            return id;
        }

        internal static object? MaterializeCollectionAssignment(
            NeoClient client, Member member, object? value, NeoValueOwnership ownership,
            NeoScript.NSGetterEvaluator.Context ctx, NeoWritePlan? plan = null,
            IReadOnlyDictionary<string, NeoGenericEnvEntry>? targetEnv = null,
            CollectionInsertion? insertion = null,
            string? currentDestinationValueId = null,
            bool initializerDefault = false,
            string? holderId = null)
        {
            // An initializer's default is checked per element, where a type argument may hold null.
            if (!initializerDefault)
                client.RequireStoredValue(member, value, script: true);
            if (value is null || value is NeoValuePayload || value is INeoValuePayloadProvider
                || value is string[] || value is IDictionary<string, string>
                || member is not (ListMember or DictionaryMember or TupleMember))
                return value;
            if (value is NeoScript.RuntimeTuple tuple)
            {
                RefuseOwnedTupleCollections(client, tuple, ctx, ownership, currentDestinationValueId, holderId);
                value = NeoScript.NSGetterEvaluator.ResolveStoredCollection(value, ctx);
            }
            // A tuple's local collection element becomes its row, as a tuple entry's does.
            insertion ??= new CollectionInsertion(plan, ctx, ownership, trackCollections: member is TupleMember && plan is not null);
            var rows = new List<MemberValue>();
            var env = targetEnv ?? (ctx.thisValue is null
                ? NeoGenericResolution.EmptyEnv
                : NeoNSFunctionRuntime.ResolveReceiverGenericEnv(client, ctx.thisValue, ctx, "Collection assignment"));
            object? payload = ComputeRuntimeConstructorPayload(client, member, value, rows,
                NeoTimestamp.Now(), item => ImportCollectionItem(client, ownership, item, ctx, plan, insertion, currentDestinationValueId),
                env, member.name, scope: null, insertion,
                selections: plan is null ? null : new NeoScript.LocalCollectionSelections.Materialization(plan, ctx, ownership),
                tupleAssignment: member is TupleMember && plan is not null && currentDestinationValueId is not null
                    ? new TupleAssignment(plan, ctx, ownership, currentDestinationValueId) : null,
                initializerDefault: initializerDefault,
                ownerId: currentDestinationValueId);
            return CallSiteWritePayload(payload, rows);
        }

        /// <summary>
        /// P223. A tuple literal can't store a collection another placed slot
        /// owns (neo-compose#3257); a tuple read whole from a slot is copied.
        /// The rows the write releases keep their collections: the tuple
        /// <paramref name="tupleId"/> it rewrites and the collection
        /// <paramref name="replacedId"/> it replaces. An unplaced
        /// <paramref name="holderId"/> only refers to the collection. A slot reads
        /// back the <paramref name="boxed"/> tuple it stores, so that one is
        /// refused where an unboxed tuple is copied.
        /// </summary>
        internal static void RefuseOwnedTupleCollections(NeoClient client, NeoScript.RuntimeTuple tuple,
            NeoScript.NSGetterEvaluator.Context ctx, NeoValueOwnership ownership, string? tupleId,
            string? holderId, string? replacedId = null, bool boxed = false)
        {
            if (!boxed && (!tuple.Literal || ((tupleId ?? holderId) is { } destination && !IsPlacedDestination(client, ownership, destination, ctx))))
                return;
            RefuseOwnedCollections(client, tuple, ctx, tupleId, replacedId, boxed);
        }

        // The object a constructor builds is placed only once the constructor returns.
        private static bool IsPlacedDestination(NeoClient client, NeoValueOwnership ownership, string destination,
            NeoScript.NSGetterEvaluator.Context ctx)
        {
            if (!client.IsPlacedValue(ownership, destination))
                return false;
            if (ctx.thisValue is not { } self || !ctx.IsConstructing(self)
                || NeoScript.NSGetterEvaluator.FindRowReference(self, ctx, observe: false) is not { } built)
                return true;
            string root = destination;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (client.TryFindOwnedParent(ownership, root, out string? parent, out ownership))
            {
                if (!seen.Add(root))
                    return false;
                root = parent;
            }
            return root != built.valueId;
        }

        private static void RefuseOwnedCollections(NeoClient client, NeoScript.RuntimeTuple tuple,
            NeoScript.NSGetterEvaluator.Context ctx, string? tupleId, string? replacedId, bool boxed)
        {
            for (int index = 0; index < tuple.Count; index++)
            {
                object? element = tuple[index];
                if (element is NeoScript.RuntimeTuple nested && (boxed || nested.Literal))
                    RefuseOwnedCollections(client, nested, ctx, tupleId, replacedId, boxed);
                // A stored Dictionary reads as a record of its entries.
                else if (element is object?[] or NeoScript.RuntimeSet or IDictionary<string, object?>
                    && NeoScript.NSGetterEvaluator.FindRowReference(element, ctx, observe: false) is { } row
                    && row.CollectionMember(client) is ListMember or DictionaryMember
                    && client.PlacedOwnerOf(row.ownership, row.valueId, tupleId, replacedId) is { } owner)
                    throw new NeoScript.NSGetterRuntimeError(client.OwnershipError(row.valueId, owner, null));
            }
        }

        private static void MaterializeDeclaredConstructorFieldPayloads(
            NeoClient client,
            NeoResolvedDeclaredConstructor resolved,
            IReadOnlyList<RuntimeConstructorField> fields,
            NeoScript.NSGetterEvaluator.Context ctx)
        {
            if (fields.Count == 0)
                return;
            NeoTimestamp nowIso = NeoTimestamp.Now();
            for (int fieldIndex = 0; fieldIndex < fields.Count; fieldIndex++)
            {
                RuntimeConstructorField field = fields[fieldIndex];
                Member member = resolved.membersBySchemaKey[field.schemaKey];
                // A null that survived the omit filter belongs to a required
                // member; ApplyDeclaredConstructorFields names it. A Class
                // member is the write target's own business.
                if (field.value is null)
                    continue;
                if (member is ClassMember or NSPropertyMember)
                    continue;
                var stagedRows = new List<MemberValue>();
                object? payload = ComputeRuntimeConstructorPayload(
                    client,
                    member,
                    field.value,
                    stagedRows,
                    nowIso,
                    value => ImportedConstructorReferenceOf(client, value, ctx),
                    member.ownerEnvironment ?? resolved.genericEnv,
                    $"{resolved.classTypeInfo.classId}.{field.schemaKey}",
                    // Deferred-ownership bookkeeping is for
                    // PrepareConstructedGraph's preflight, which only runs on
                    // the staged-graph path. Here the adoption already
                    // happened above, so there is nothing to record.
                    scope: null);
                field.value = CallSiteWritePayload(payload, stagedRows);
            }
        }

        /// <summary>
        /// Wraps a computed payload for the write path: the staged child rows
        /// travel in the envelope so the write publishes them alongside the row
        /// it mints. A payload with no child rows and no <c>classId</c> is
        /// passed through bare, so a scalar reaches the write target exactly as
        /// it does today.
        /// </summary>
        private static object? CallSiteWritePayload(
            object? payload,
            List<MemberValue> stagedRows)
        {
            object? value = payload;
            string? classId = null;
            if (payload is NeoValuePayload wrapped)
            {
                // Its rows are already in `stagedRows`:
                // ComputeRuntimeConstructorPayload appends them.
                value = wrapped.value;
                classId = wrapped.classId;
            }
            var comparer = (payload as NeoValuePayload)?.comparer;
            if (stagedRows.Count == 0 && classId is null && comparer is null)
                return value;
            return new NeoValuePayload(value, classId, stagedRows) { comparer = comparer };
        }

        /// <summary>
        /// Resolves a generated value nested inside a supplied collection to
        /// the row the constructed instance will reference, adopting it into
        /// Session first. The import is what applies the ordinary ownership
        /// rules — a parentless Session row attaches as-is, an already-parented
        /// one is rejected by name, and a Save/Asset one is cloned — so a
        /// collection entry behaves exactly like a Class member assigned at the
        /// call site.
        /// </summary>
        private static NeoConstructorValueReference? ImportedConstructorReferenceOf(
            NeoClient client,
            object? value,
            NeoScript.NSGetterEvaluator.Context ctx)
        {
            NeoConstructorValueReference? source =
                NeoScript.NSGetterEvaluator.ConstructorReferenceOf(value, ctx);
            if (source is null)
                return null;
            if (string.IsNullOrEmpty(source.Value.valueId))
                return source;
            string importedId = NeoScriptExecutor.ImportClassValueReference(
                client,
                NeoValueOwnership.Session,
                source.Value.valueId,
                ctx);
            return new NeoConstructorValueReference(
                importedId,
                NeoValueOwnership.Session);
        }

        private static object? MarshalDeclaredConstructorArgument(
            NeoClient client,
            NeoResolvedDeclaredConstructor resolved,
            NeoDeclaredConstructorArgument argument,
            NeoScript.NSGetterEvaluator.Context ctx)
        {
            ConstructorRecord? record = resolved.link.record;
            if (record is null)
            {
                throw new InvalidOperationException(
                    $"Declared constructor call on class '{resolved.schemaClass.name}' supplies argument '{argument.name}' but resolved to the implicit parameterless constructor.");
            }
            FunctionArgumentTypeInfo? declared = null;
            foreach (FunctionArgumentTypeInfo candidate in record.argumentTypes)
            {
                if (candidate.name != argument.name)
                    continue;
                declared = candidate;
                break;
            }
            if (declared is null)
            {
                throw new InvalidOperationException(
                    $"Declared constructor '{record.id}' on class '{resolved.schemaClass.name}' does not declare argument '{argument.name}'.");
            }
            if (declared.mode == NeoParameterModeKind.Out)
            {
                if (argument.value is not (NeoScript.NeoOutReference or NeoOutArgument))
                    throw new NeoScript.NSGetterRuntimeError($"Constructor '{record.id}' parameter '{declared.name}' requires an out argument.");
                return argument.value;
            }
            TypeInfo effectiveDeclared =
                NeoNSFunctionRuntime.ResolveInvocationTypeInfo(
                    client,
                    declared,
                    resolved.genericEnv);
            object? suppliedValue = argument.value;
            if (argument.value is NeoConstructorValueReference reference)
            {
                suppliedValue = UnwrapStoredConstructorArgument(
                    client, reference, effectiveDeclared, ctx,
                    $"argument '{argument.name}' of constructor '{record.id}'");
            }
            try
            {
                return NeoScriptValueMarshaller.Normalize(
                    client,
                    NeoValueOwnership.Session,
                    suppliedValue,
                    effectiveDeclared,
                    ctx,
                    $"argument '{argument.name}' of constructor '{record.id}'");
            }
            catch (InvalidOperationException) when (suppliedValue is null && effectiveDeclared.required
                && effectiveDeclared.type != MemberKind.Null && !NeoTypeRules.IsValueKind(effectiveDeclared.type))
            {
                throw NullConstructorArgument(client, record, argument.name);
            }
        }

        // Value collections are copied during construction, unlike Class
        // references. Retain only their origin for scalar entry provenance;
        // registering them as evaluator row references would change ownership.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object,
            NeoScript.NSGetterEvaluator.RowReference> ConstructorCollectionOrigins = new();

        internal static bool TryGetConstructorCollectionOrigin(object collection, out NeoScript.NSGetterEvaluator.RowReference? origin) =>
            ConstructorCollectionOrigins.TryGetValue(collection, out origin);

        internal static NeoScript.NSGetterEvaluator.RowReference? ConstructorCollectionOrigin(object collection) =>
            ConstructorCollectionOrigins.TryGetValue(collection, out var origin) ? origin : null;

        internal static void RecordConstructorCollectionOrigin(object collection, NeoScript.NSGetterEvaluator.RowReference origin) =>
            ConstructorCollectionOrigins.AddOrUpdate(collection, origin);

        internal static void PreserveConstructorCollectionOrigin(object source, object destination)
        {
            if (!ReferenceEquals(source, destination)
                && ConstructorCollectionOrigins.TryGetValue(source, out var origin))
                ConstructorCollectionOrigins.Add(destination, origin);
        }

        private static object? UnwrapStoredConstructorArgument(
            NeoClient client,
            NeoConstructorValueReference reference,
            TypeInfo declaredType,
            NeoScript.NSGetterEvaluator.Context ctx,
            string subject)
        {
            if (reference.ownership is not NeoValueOwnership ownership)
                throw new InvalidOperationException($"Stored {subject} has no storage ownership.");
            var declared = NeoTypeRules.Declared(declaredType);
            Member? member;
            using (client.SuppressValueReads())
            {
                // Keep the authored field when present. A non-generic class
                // parameter already describes a detached asset, so avoid
                // searching every saved recipe that references the asset.
                if (ownership == NeoValueOwnership.Asset
                    && declared is ClassTypeInfo { typeArguments: not { Count: > 0 } } slot
                    && !client.ResolveClassNode(slot.classId).DeclaresParam)
                    client.TryInferDirectMemberForValueId(reference.valueId, out member);
                else
                    client.TryInferMemberForValueId(reference.valueId, out member);
            }
            // Resolve typed row links before Normalize validates their values.
            // Keep Class rows in this evaluator context so they retain identity.
            var active = new HashSet<(NeoValueOwnership, string)>();
            return Read(reference.valueId, member, ownership, declared);

            object? Read(
                string valueId, Member? sourceMember, NeoValueOwnership storage, TypeInfo expectedType)
            {
                client.TryGetReplayReference(valueId, out MemberValue? row, storage);
                if (client.LoadReferencedPartition(valueId, row))
                    client.TryGetReplayReference(valueId, out row, storage);
                if (row is null or { IsRemoved: true })
                    throw new InvalidOperationException(
                        $"Stored {subject} references missing value '{valueId}' in {storage} storage.");
                // Constructor-only rows have no field placement to supply a descriptor.
                // Decode their children through the declared parameter type, including tuples.
                bool unplaced = sourceMember is null;
                sourceMember ??= NeoTypeBindingViews.View(NeoTypeBindings.ArgumentOf(expectedType));
                // Selection Sets store ids directly, rather than child value rows.
                bool selectionSet = expectedType.type == MemberKind.Set && sourceMember is
                    EnumMember { Selection: NeoMemberSelectionKind.Multi }
                    or LookupMember { Selection: NeoMemberSelectionKind.Multi }
                    or DialogueLookupMember { Selection: NeoMemberSelectionKind.Multi };
                if (selectionSet || expectedType.type is not (MemberKind.List or MemberKind.Set or MemberKind.Dictionary))
                    return NeoScript.NSGetterEvaluator.UnwrapRow(row, ctx, storage, sourceMember);
                if (sourceMember is not null
                    && ((expectedType.type == MemberKind.List && sourceMember is not ListMember)
                        || (expectedType.type == MemberKind.Set && sourceMember is not SetMember)
                        || (expectedType.type == MemberKind.Dictionary && sourceMember is not DictionaryMember)))
                    throw new InvalidOperationException(
                        $"Stored {subject} value '{valueId}' has no matching {expectedType.type} member.");
                TypeInfo? entryType = expectedType switch
                {
                    FunctionArgumentTypeInfo argument => argument.entryTypeInfo,
                    CollectionTypeInfo collection => collection.entryTypeInfo,
                    _ => null,
                };
                if (entryType is null)
                    throw new InvalidOperationException($"Stored {subject} has no declared collection entry type.");
                if (!active.Add((storage, valueId)))
                    throw new InvalidOperationException(
                        $"Stored {subject} contains a cyclic collection reference at value '{valueId}'.");
                try
                {
                    Member? entryMember = null;
                    if (sourceMember is not null
                        && !TryResolveCollectionEntryMember(client, sourceMember, out entryMember))
                        throw new InvalidOperationException(
                            $"Stored {subject} value '{valueId}' has no declared collection entry member.");
                    if (entryMember is not null)
                        entryMember = NeoGenericResolution.SubstituteMember(
                            client, entryMember, NeoGenericResolution.RowEnv(client, row, sourceMember!));
                    NeoValueOwnership entryStorage = client.ChildOwnership(entryMember, storage);

                    // Constructor-only collections use their declared argument
                    // type; they need not also occupy a schema member.
                    switch (expectedType.type)
                    {
                        case MemberKind.List or MemberKind.Set when row is ArrayMemberValue listRow:
                            if (listRow.value is null)
                                return null;
                            IEnumerable<string> ids = sourceMember is ListMember list && client.IsUnorderedList(list)
                                ? client.GetUnorderedListEntryIds(valueId)
                                : listRow.value;
                            // An unordered field once shared its row with the argument.
                            if (unplaced && listRow.value.Length == 0)
                                ids = client.GetUnorderedListEntryIds(valueId);
                            var values = new List<object?>();
                            foreach (string id in ids)
                                values.Add(Read(id, entryMember, entryStorage, entryType));
                            // One array per row: List.ToArray() hands every
                            // empty list the shared Array.Empty singleton, and
                            // the origins table keys on reference identity.
                            var result = new object?[values.Count];
                            values.CopyTo(result);
                            ConstructorCollectionOrigins.Add(result, new NeoScript.NSGetterEvaluator.RowReference(
                                valueId, storage, member: sourceMember));
                            return result;
                        case MemberKind.Dictionary when row is ObjectMemberValue dictionaryRow:
                            if (dictionaryRow.value is null)
                                return null;
                            if (client.TryResolveDictionaryKeyMember(sourceMember, row) is Member keyMember)
                            {
                                TypeInfo keyType = NeoScript.NeoCollectionContract.Key((CollectionTypeInfo)NeoTypeRules.Plain(expectedType));
                                var equality = NeoScript.NSGetterEvaluator.StoredEquality(row, NeoTypeBindings.FromTypeInfo(keyType), storage, ctx);
                                var hydrated = new NeoScript.RuntimeDictionary(equality, dictionaryRow.value.Count);
                                NeoValueOwnership keyStorage = client.ChildOwnership(keyMember, storage);
                                foreach (var pair in dictionaryRow.value)
                                {
                                    object key = Read(pair.Key, keyMember, keyStorage, keyType)
                                        ?? throw new InvalidOperationException($"Stored {subject} has a null key at '{pair.Key}'.");
                                    hydrated.TryAddKey(key, Read(pair.Value, entryMember, entryStorage, entryType));
                                }
                                RecordConstructorCollectionOrigin(hydrated, new NeoScript.NSGetterEvaluator.RowReference(
                                    valueId, storage, member: sourceMember));
                                return hydrated;
                            }
                            var valuesByKey = new Dictionary<string, object?>(
                                dictionaryRow.value.Count, StringComparer.Ordinal);
                            foreach (var pair in dictionaryRow.value)
                                valuesByKey[pair.Key] = Read(pair.Value, entryMember, entryStorage, entryType);
                            ConstructorCollectionOrigins.Add(valuesByKey, new NeoScript.NSGetterEvaluator.RowReference(
                                valueId, storage, member: sourceMember));
                            return valuesByKey;
                        default:
                            throw new InvalidOperationException(
                                $"Stored {subject} value '{valueId}' does not match its declared collection shape.");
                    }
                }
                finally
                {
                    active.Remove((storage, valueId));
                }
            }
        }

        /// <summary>
        /// Validates all class/type-info/member metadata carried by constructor IR
        /// without inspecting argument values. The evaluator invokes this
        /// before evaluating any argument pointer, matching NeoScript's
        /// compile-time call-shape ordering and preventing stale IR from
        /// running argument side effects.
        /// </summary>
        internal static RuntimeConstructorMetadata
            ValidateRuntimeClassConstructorMetadata(
            NeoClient client,
            ClassTypeInfo classTypeInfo,
            IReadOnlyList<RuntimeConstructorField> fields,
            IReadOnlyDictionary<string, TypeBinding>? classArguments = null,
            IReadOnlyDictionary<string, NeoGenericEnvEntry>? enclosingEnv = null,
            bool replayStoredInstance = false,
            IReadOnlyDictionary<string, NeoGenericEnvEntry>? slotOwnerEnv = null)
        {
            AssertMemberWiseConstructionIsAvailable(
                client,
                classTypeInfo.classId);
            return ValidateRuntimeClassConstructorMetadataCore(
                client,
                classTypeInfo,
                fields,
                classArguments: classArguments,
                replayStoredInstance: replayStoredInstance,
                enclosingEnv: enclosingEnv,
                slotOwnerEnv: slotOwnerEnv);
        }

        private static RuntimeConstructorMetadata
            ValidateRuntimeClassConstructorMetadataCore(
                NeoClient client,
                ClassTypeInfo classTypeInfo,
                IReadOnlyList<RuntimeConstructorField> fields,
                bool requireSuppliedRequiredFields = true,
                IReadOnlyDictionary<string, TypeBinding>? classArguments = null,
                bool replayStoredInstance = false,
                IReadOnlyDictionary<string, NeoGenericEnvEntry>? enclosingEnv = null,
                IReadOnlyDictionary<string, NeoGenericEnvEntry>? slotOwnerEnv = null)
        {
            ConstructorSchemaCache? constructorCache = null;
            ConstructorMetadataCacheKey cacheKey = default;
            bool cacheEmptyFieldMetadata = fields.Count == 0
                && classTypeInfo.typeArguments is null
                && classArguments is null;
            if (cacheEmptyFieldMetadata)
            {
                constructorCache = ConstructorSchemaCaches.GetOrCreateValue(
                    client);
                cacheKey = new ConstructorMetadataCacheKey(
                    classTypeInfo,
                    requireSuppliedRequiredFields,
                    replayStoredInstance);
                lock (constructorCache.gate)
                {
                    if (constructorCache.emptyFieldMetadata.TryGetValue(
                            cacheKey,
                            out RuntimeConstructorMetadata? cached))
                    {
                        return cached;
                    }
                }
            }
            if (!client.TryGetClass(classTypeInfo.classId, out NeoSchemaClass? schemaClass))
            {
                throw new InvalidOperationException(
                    $"NeoScript construction references missing class '{classTypeInfo.classId}'.");
            }
            if (schemaClass!.IsAbstract)
            {
                throw new InvalidOperationException(
                    $"Cannot construct abstract class '{schemaClass.name}'.");
            }
            if (classTypeInfo.type != MemberKind.Class)
            {
                throw new InvalidOperationException(
                    $"Class constructor for '{classTypeInfo.classId}' carries non-class runtime kind metadata '{classTypeInfo.type}'.");
            }
            if (!replayStoredInstance
                && client.TryResolveSchemaClassAllowedOwnership(
                    classTypeInfo.classId,
                    out NeoValueOwnership allowedOwnership)
                && allowedOwnership == NeoValueOwnership.Asset)
            {
                throw new InvalidOperationException(
                    $"Cannot construct immutable-only class '{schemaClass.name}'.");
            }
            // The slot's arguments read the owner's params where it was read (P127 §1.2).
            IReadOnlyDictionary<string, NeoGenericEnvEntry> genericEnv =
                ResolveRuntimeInstanceEnv(
                    client,
                    classTypeInfo.classId,
                    classArguments,
                    slotOwnerEnv);
            string? unboundParamId = NeoGenericResolution.FirstUnboundParamId(
                genericEnv);
            if (unboundParamId is not null
                && classArguments is null
                && classTypeInfo.typeArguments is not null)
            {
                // `new Box<int>()` closes Box through its own type arguments.
                classArguments = ResolveConstructionTypeArguments(
                    client,
                    classTypeInfo.typeArguments,
                    enclosingEnv);
                genericEnv = ResolveRuntimeInstanceEnv(
                    client,
                    classTypeInfo.classId,
                    classArguments,
                    ConstructionArgumentEnv(classTypeInfo.typeArguments, enclosingEnv));
                unboundParamId = NeoGenericResolution.FirstUnboundParamId(
                    genericEnv);
            }
            else
            {
                ValidateRuntimeConstructorTypeArguments(
                    client,
                    classTypeInfo,
                    genericEnv);
            }
            if (unboundParamId is not null)
            {
                throw new InvalidOperationException(
                    $"Cannot construct open generic class '{schemaClass.name}'; generic param '{unboundParamId}' is unbound. Construct a closed named descendant.");
            }
            RuntimeClassPlan classPlan = ResolveRuntimeClassPlan(
                client,
                classTypeInfo.classId,
                genericEnv,
                classArguments);
            Dictionary<string, MergedSchemaEntry> schemaByKey =
                classPlan.schemaByKey;
            Dictionary<string, Member> membersBySchemaKey =
                classPlan.membersBySchemaKey;

            var suppliedSchemaKeys = new HashSet<string>();
            for (int fieldIndex = 0; fieldIndex < fields.Count; fieldIndex++)
            {
                RuntimeConstructorField field = fields[fieldIndex];
                if (!suppliedSchemaKeys.Add(field.schemaKey))
                {
                    throw new InvalidOperationException(
                        $"Class constructor for '{classTypeInfo.classId}' contains duplicate field '{field.schemaKey}'.");
                }
            }
            foreach (var (entry, member) in classPlan.stored)
            {
                if (!replayStoredInstance
                    && RejectsImmutableMember(client, member)
                    && RequiresRuntimeConstructorArgument(member))
                {
                    throw new InvalidOperationException(
                        $"Cannot construct '{schemaClass.name}' at runtime: Immutable member '{entry.schemaKey}'/'{entry.memberId}' is required and has no initializer.");
                }
                // A declared constructor never has to name every required
                // field at the call site — its body may set them — so this
                // check is off for that path and the finished instance is
                // checked instead (P43 §6.1).
                if (requireSuppliedRequiredFields
                    && RequiresRuntimeConstructorArgument(member)
                    && !suppliedSchemaKeys.Contains(entry.schemaKey))
                {
                    throw new InvalidOperationException(
                        $"Class constructor for '{classTypeInfo.classId}' is missing required field '{entry.schemaKey}'/'{entry.memberId}'. Regenerate the NeoScript IR from the current schema.");
                }
            }
            for (int fieldIndex = 0; fieldIndex < fields.Count; fieldIndex++)
            {
                RuntimeConstructorField field = fields[fieldIndex];
                if (!schemaByKey.TryGetValue(field.schemaKey, out MergedSchemaEntry? entry)
                    || entry.memberId != field.memberId)
                {
                    throw new InvalidOperationException(
                        $"Class constructor for '{classTypeInfo.classId}' contains stale field '{field.schemaKey}'/'{field.memberId}'. Regenerate the NeoScript IR from the current schema.");
                }
                Member member = membersBySchemaKey[field.schemaKey];
                if (!IsStoredConstructorMember(member) && member is not NSPropertyMember)
                {
                    throw new InvalidOperationException(
                        $"Class constructor field '{field.schemaKey}' references non-stored member '{entry.memberId}'.");
                }
                if (!replayStoredInstance && RejectsImmutableMember(client, member))
                {
                    throw new InvalidOperationException(
                        $"Class constructor field '{field.schemaKey}' sets Immutable member '{entry.memberId}'. Runtime construction reads Immutable members from their declaration.");
                }
            }
            var metadata = new RuntimeConstructorMetadata
            {
                replayStoredInstance = replayStoredInstance,
                membersBySchemaKey = membersBySchemaKey,
                genericEnv = genericEnv,
                classPlan = classPlan,
            };
            if (constructorCache is not null)
            {
                lock (constructorCache.gate)
                {
                    constructorCache.emptyFieldMetadata[cacheKey] = metadata;
                }
            }
            return metadata;
        }

        /// <summary>
        /// Whether a slot of base class <paramref name="slotClassId"/>, its
        /// <paramref name="slotArguments"/> read in <paramref name="ownerEnv"/>,
        /// closes <paramref name="construction"/>'s own params as its type
        /// arguments do (P127 §1.2: <c>new ListBox&lt;T&gt;()</c> in
        /// <c>Box&lt;List&lt;T&gt;&gt;</c>), so the construction reads them
        /// through the slot. Only a construction naming type arguments can be
        /// checked.
        /// </summary>
        internal static bool BaseSlotCloses(
            NeoClient client,
            string? slotClassId,
            IReadOnlyDictionary<string, TypeBinding> slotArguments,
            ClassTypeInfo construction,
            IReadOnlyDictionary<string, NeoGenericEnvEntry>? ownerEnv)
        {
            if (construction.typeArguments is null || slotClassId is null)
                return false;
            IList<NeoSchemaClass> chain = client.ResolveClassInheritanceChain(construction.classId);
            bool derives = false;
            foreach (NeoSchemaClass ancestor in chain)
            {
                if (ancestor.id == slotClassId)
                {
                    derives = true;
                    break;
                }
            }
            if (!derives)
                return false;
            IReadOnlyDictionary<string, NeoGenericEnvEntry> env =
                NeoGenericResolution.ResolveInstanceEnv(chain, slotArguments, client, ownerEnv);
            foreach (var pair in construction.typeArguments)
            {
                if (!env.TryGetValue(pair.Key, out NeoGenericEnvEntry? entry)
                    || !entry.IsBound
                    || !client.TryGetMember(entry.memberId!, out Member? binding))
                {
                    return false;
                }
                TypeInfo slotType = NeoNSFunctionRuntime.TypeInfoFromBindingMember(
                    client,
                    binding,
                    NeoGenericResolution.BindingEnv(env, entry),
                    new HashSet<string>());
                TypeInfo argument = NeoNSFunctionRuntime.ResolveInvocationTypeInfo(
                    client,
                    pair.Value,
                    ownerEnv ?? NeoGenericResolution.EmptyEnv);
                if (!NeoClient.TypeInfoMatches(slotType, argument))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// The class arguments a construction's type arguments name: a closed
        /// type's own binding, or for an enclosing <c>T</c>, the type its
        /// binding in <paramref name="enclosingEnv"/> stands for.
        /// </summary>
        private static Dictionary<string, TypeBinding>
            ResolveConstructionTypeArguments(
                NeoClient client,
                IReadOnlyDictionary<string, TypeInfo> typeArguments,
                IReadOnlyDictionary<string, NeoGenericEnvEntry>? enclosingEnv)
        {
            var classArguments = new Dictionary<string, TypeBinding>(
                typeArguments.Count,
                StringComparer.Ordinal);
            foreach (var pair in typeArguments)
            {
                if (pair.Value is GenericTypeInfo parameter)
                {
                    classArguments[pair.Key] = EnclosingBinding(client, pair.Key, parameter, enclosingEnv);
                    continue;
                }
                TypeInfo argument = pair.Value;
                // `new Bag<List<T>>()` closes the `T` it wraps through the enclosing instance.
                if (NeoNSFunctionRuntime.ContainsGeneric(argument))
                {
                    if (enclosingEnv is null)
                    {
                        throw new InvalidOperationException(
                            $"Class constructor type argument '{pair.Key}' wraps an enclosing generic param outside an instance of its class.");
                    }
                    argument = NeoGenericResolution.SubstituteTypeInfo(client, argument, enclosingEnv);
                }
                classArguments[pair.Key] = NeoTypeBindings.FromTypeInfo(NeoTypeRules.Declared(argument));
            }
            return classArguments;
        }

        /// <summary>
        /// The environment a construction's arguments read the owner's
        /// params in: <paramref name="enclosingEnv"/>, overlaid with the
        /// owner entries each enclosing <c>T</c> it names carries, so
        /// <c>new Bag&lt;T&gt;()</c> with <c>T</c> bound to
        /// <c>List&lt;U&gt;</c> under <c>{U: Seed}</c> reads <c>U</c> there
        /// (P127 §1.2).
        /// </summary>
        private static IReadOnlyDictionary<string, NeoGenericEnvEntry>? ConstructionArgumentEnv(
            IReadOnlyDictionary<string, TypeInfo> typeArguments,
            IReadOnlyDictionary<string, NeoGenericEnvEntry>? enclosingEnv)
        {
            if (enclosingEnv is null)
                return null;
            IReadOnlyDictionary<string, NeoGenericEnvEntry> env = enclosingEnv;
            foreach (TypeInfo typeArgument in typeArguments.Values)
            {
                if (typeArgument is GenericTypeInfo parameter
                    && enclosingEnv.TryGetValue(parameter.genericParamId, out NeoGenericEnvEntry? entry))
                {
                    env = NeoGenericResolution.BindingEnv(env, entry);
                }
            }
            return env;
        }

        private static TypeBinding EnclosingBinding(
            NeoClient client,
            string parameterId,
            GenericTypeInfo parameter,
            IReadOnlyDictionary<string, NeoGenericEnvEntry>? enclosingEnv)
        {
            if (enclosingEnv is null)
            {
                throw new InvalidOperationException(
                    $"Class constructor type argument '{parameterId}' names generic param '{parameter.genericParamId}' outside an instance of its class.");
            }
            if (!enclosingEnv.TryGetValue(parameter.genericParamId, out NeoGenericEnvEntry? entry)
                || !entry.IsBound
                || string.IsNullOrEmpty(entry.memberId))
            {
                throw new InvalidOperationException(
                    $"Class constructor type argument '{parameterId}' names generic param '{parameter.genericParamId}', which the enclosing instance leaves unbound.");
            }
            return NeoTypeBindings.ArgumentOfEntry(client, entry, enclosingEnv);
        }

        private static void ValidateRuntimeConstructorTypeArguments(
            NeoClient client,
            ClassTypeInfo classTypeInfo,
            IReadOnlyDictionary<string, NeoGenericEnvEntry> genericEnv)
        {
            if (classTypeInfo.typeArguments is null)
                return;
            foreach (var pair in classTypeInfo.typeArguments)
            {
                if (!genericEnv.TryGetValue(pair.Key, out NeoGenericEnvEntry? binding)
                    || !binding.IsBound
                    || string.IsNullOrEmpty(binding.memberId))
                {
                    throw new InvalidOperationException(
                        $"Class constructor type argument '{pair.Key}' is not a bound parameter of closed class '{classTypeInfo.classId}'.");
                }
                if (!client.TryGetMember(binding.memberId!, out Member? bindingMember))
                {
                    throw new InvalidOperationException(
                        $"Class constructor type argument '{pair.Key}' references missing binding member '{binding.memberId}'.");
                }
                // `Holder<T>`'s `Bag<T> C = new Bag<T> { N = 3 }` names the
                // instance's `T`, which the slot being initialized closes, as
                // `new() { Own = [] }` in `Cell<List<U>>` does inside one.
                if (NeoNSFunctionRuntime.ContainsGeneric(pair.Value))
                    continue;
                if (!RuntimeConstructorTypeMatchesMember(
                        client,
                        pair.Value,
                        bindingMember))
                {
                    throw new InvalidOperationException(
                        $"Class constructor type argument '{pair.Key}' does not match closed class '{classTypeInfo.classId}' binding member '{binding.memberId}'.");
                }
            }
        }

        private static bool RuntimeConstructorTypeMatchesMember(
            NeoClient client,
            TypeInfo typeInfo,
            Member member)
        {
            if (typeInfo is ReferenceTypeInfo && member is LookupMember)
                return NeoClient.TypeInfoMatches(typeInfo, NeoNSFunctionRuntime.TypeInfoFromBindingMember(
                    client, member, NeoGenericResolution.EmptyEnv, new HashSet<string>(),
                    NeoNSFunctionRuntime.BindingTypeProjection.Stored));
            MemberKind memberType = member is ClassMember slot ? slot.TypeKind : member.kind;
            if (typeInfo.type != memberType
                || typeInfo.required != (member.Requirement == NeoMemberRequirementKind.Required))
            {
                return false;
            }
            if (member is TupleMember)
                return NeoClient.TypeInfoMatches(typeInfo, NeoNSFunctionRuntime.TypeInfoFromBindingMember(
                    client, member, NeoGenericResolution.EmptyEnv, new HashSet<string>(),
                    NeoNSFunctionRuntime.BindingTypeProjection.Stored));
            if (typeInfo is ClassTypeInfo classType
                && member is ClassMember classMember)
            {
                return classType.classId == classMember.DeclaredClassId;
            }
            if (typeInfo is InterfaceTypeInfo interfaceType
                && member is ClassMember interfaceMember)
            {
                return interfaceType.interfaceId == interfaceMember.DeclaredInterfaceId;
            }
            if (typeInfo is EnumTypeInfo enumType
                && member is EnumMember enumMember)
            {
                return enumType.enumId == enumMember.enumId;
            }
            if (typeInfo is CollectionTypeInfo collectionType
                && member is ListMember listMember
                && client.TryGetMember(
                    listMember.entryMemberId,
                    out Member? listEntry))
            {
                return RuntimeConstructorTypeMatchesMember(
                    client,
                    collectionType.entryTypeInfo,
                    listEntry);
            }
            if (typeInfo is CollectionTypeInfo dictionaryType
                && member is DictionaryMember dictionaryMember
                && client.TryGetMember(
                    dictionaryMember.entryMemberId,
                    out Member? dictionaryEntry))
            {
                TypeInfo keyType = NeoScript.NeoCollectionContract.Key(dictionaryType);
                if (dictionaryMember.keyMemberId is string keyId)
                {
                    if (!client.TryGetMember(keyId, out Member? key) || !RuntimeConstructorTypeMatchesMember(client, keyType, key))
                        return false;
                }
                else if (dictionaryMember.keyEnumId is string enumId
                    ? keyType is not EnumTypeInfo keyEnum || keyEnum.enumId != enumId
                    : keyType.type != MemberKind.String)
                    return false;
                return RuntimeConstructorTypeMatchesMember(client, dictionaryType.entryTypeInfo, dictionaryEntry);
            }
            return true;
        }

        internal static bool RequiresRuntimeConstructorArgument(
            Member member)
        {
            return member.Requirement == NeoMemberRequirementKind.Required && !HasExplicitDefaultValue(member);
        }

        internal static bool IsStoredConstructorMember(Member member)
        {
            return member.Modifier != NeoMemberModifierKind.Static
                && member is not NSPropertyMember
                && member is not FunctionMember
                && member is not NSFunctionMember;
        }

        /// <summary>
        /// A member whose declared value every instance shares. It is fixed
        /// (<c>readonly</c> or Immutable), neither its declaration nor any
        /// row that declaration owns reads <c>this</c> or a constructor
        /// argument, nothing in the value is writable, and only Immutable rows
        /// run an initializer or constructor. Instances that omit it read one
        /// declaration value; see <see cref="NeoClient.ConstantDeclarationValueId"/>.
        /// </summary>
        internal static bool IsConstantMember(NeoClient client, Member member)
        {
            if (!MayBeConstant(member)
                || MemberValueFactory.DefaultOf(member) is not MemberValueBase declared)
            {
                return false;
            }
            Fixedness fixedness = FixednessOf(member, Fixedness.Writable);
            ConstructorSchemaCache cache = ConstructorSchemaCaches.GetOrCreateValue(client);
            string identity = member.RuntimeDeclarationIdentity;
            lock (cache.gate)
            {
                if (cache.constantMembers.TryGetValue(identity, out bool cached))
                    return cached;
            }
            bool constant = !DeclarationVaries(
                client,
                member,
                declared,
                null,
                new ConstantScope(fixedness, ownsReads: true),
                new ConstantWalk());
            lock (cache.gate)
                cache.constantMembers[identity] = constant;
            return constant;
        }

        /// <summary>
        /// The schema-only half of <see cref="IsConstantMember"/>: a stored,
        /// fixed member.
        /// </summary>
        internal static bool MayBeConstant(Member member)
        {
            return IsStoredConstructorMember(member)
                && FixednessOf(member, Fixedness.Writable) != Fixedness.Writable;
        }

        /// <summary>Whether a value can change after construction, and why not.</summary>
        private enum Fixedness
        {
            Writable,
            ReadOnly,
            Immutable,
        }

        /// <summary>A member's fixedness; Inherit storage takes an Immutable parent's.</summary>
        private static Fixedness FixednessOf(Member member, Fixedness parent)
        {
            NeoMemberStorage storage = member.Storage;
            if (storage == NeoMemberStorage.Immutable
                || (storage == NeoMemberStorage.Inherit && parent == Fixedness.Immutable))
            {
                return Fixedness.Immutable;
            }
            return member.Mutability == NeoMemberMutabilityKind.ReadOnly
                ? Fixedness.ReadOnly
                : Fixedness.Writable;
        }

        /// <summary>
        /// How a fixed value is checked. <see cref="ownsReads"/> is false for
        /// a child the value omits: it takes its own declaration, whose
        /// <c>this</c> is the shared value.
        /// </summary>
        private readonly struct ConstantScope
        {
            internal readonly Fixedness fixedness;
            internal readonly bool ownsReads;

            internal ConstantScope(Fixedness fixedness, bool ownsReads)
            {
                this.fixedness = fixedness;
                this.ownsReads = ownsReads;
            }

            internal bool Immutable => fixedness == Fixedness.Immutable;
        }

        /// <summary>
        /// Rows, omitted children, and classes one constant check has visited,
        /// with the scope each was checked under.
        /// </summary>
        private sealed class ConstantWalk
        {
            internal readonly HashSet<(string, Fixedness, bool)> rows = new();
            internal readonly HashSet<(string, Fixedness, bool)> declarations = new();
            internal readonly HashSet<(string, Fixedness)> classes = new();
        }

        /// <summary>
        /// Whether a fixed declared value can differ between instances or
        /// change after construction: the declaration, or a row it owns,
        /// reads its instance, the value holds a writable row, or a row
        /// outside the Immutable family runs code. Owned rows are followed
        /// exactly as cloning follows them; a Lookup only references. A child
        /// the value omits takes its own declaration, whose <c>this</c> is
        /// the shared value, so only what it holds counts.
        /// </summary>
        private static bool DeclarationVaries(
            NeoClient client,
            Member member,
            MemberValueBase body,
            string? rowId,
            ConstantScope scope,
            ConstantWalk walk)
        {
            bool ownsReads = scope.ownsReads;
            // Each instance runs a readonly value's initializer or constructor
            // when it is constructed, and that code can read mutable state.
            // Immutable values are evaluated on load either way.
            if (!scope.Immutable
                && (body.init is not null
                    || body is MemberValue { hasInstanceConstructorId: true } or MemberValue { constructorArgs: not null }))
            {
                return true;
            }
            if (body.init is InitializerBody init)
            {
                // A missing body is a stale export; its reads are unknown.
                if (ownsReads
                    && (init.compiled is not FunctionWithReturnType compiled
                        || (compiled.readsInstanceParameters ??= ReadsInstanceParameters(compiled))))
                {
                    return true;
                }
                // The initializer decides the value, so any value of its type must be fixed.
                return TypeHoldsWritable(client, member, Fixedness.Immutable, walk);
            }
            if (ownsReads && body is MemberValue { constructorArgs: { } arguments })
            {
                foreach (JToken? argument in arguments.Values)
                {
                    if (HoldsUnboundMemberTarget(argument))
                        return true;
                }
            }
            switch (member)
            {
                case ClassMember classMember:
                    {
                        Dictionary<string, string>? children = body switch
                        {
                            ObjectMemberValueBase declared => declared.value,
                            ObjectMemberValue row => row.value,
                            _ => null,
                        };
                        if (children is null)
                            return false;
                        int owned = 0;
                        string bodyClassId = classMember.RowClassId(body.classId);
                        Dictionary<string, TypeBinding>? bodyStamp = body switch
                        {
                            ObjectMemberValueBase declared => declared.genericBindings,
                            MemberValue row => row.genericBindings,
                            _ => null,
                        };
                        foreach (MergedSchemaEntry entry in ResolveMergedSchema(
                            client,
                            bodyClassId,
                            client.SlotClassArguments(classMember, bodyClassId, bodyStamp)))
                        {
                            if (!client.TryGetMember(entry.memberId, out Member? child))
                                return true;
                            child = NeoInterfaceDispatch.Of(client).StoredMember(child);
                            bool hasRow = children.TryGetValue(entry.schemaKey, out string? childId);
                            if (hasRow)
                                owned++;
                            else if (!IsStoredConstructorMember(child))
                                continue;
                            Fixedness childFixedness = FixednessOf(child, scope.fixedness);
                            if (childFixedness == Fixedness.Writable)
                                return true;
                            if (hasRow)
                            {
                                if (RowVaries(client, child, childId!, new ConstantScope(childFixedness, ownsReads), walk))
                                    return true;
                            }
                            else if (MemberValueFactory.DefaultOf(child) is MemberValueBase childDeclared
                                && walk.declarations.Add((child.RuntimeDeclarationIdentity, childFixedness, false))
                                && DeclarationVaries(
                                    client,
                                    child,
                                    childDeclared,
                                    null,
                                    new ConstantScope(childFixedness, ownsReads: false),
                                    walk))
                            {
                                return true;
                            }
                        }
                        // A key outside the schema is stale; its row is unknown.
                        return owned != children.Count;
                    }
                case TupleMember tupleMember:
                    {
                        string[]? entries = body switch
                        {
                            ArrayMemberValueBase declared => declared.value,
                            ArrayMemberValue row => row.value,
                            _ => null
                        };
                        if (entries is null)
                            return false;
                        if (entries.Length != tupleMember.elementMemberIds.Length)
                            return true;
                        for (int index = 0; index < entries.Length; index++)
                            if (EntriesVary(client, tupleMember.elementMemberIds[index], new[] { entries[index] }, scope, walk))
                                return true;
                        return false;
                    }
                case ListMember listMember:
                    {
                        // Each instance can change a readonly collection's membership.
                        if (scope.fixedness == Fixedness.ReadOnly)
                            return true;
                        string[]? entries = body switch
                        {
                            ArrayMemberValueBase declared => declared.value,
                            ArrayMemberValue row => row.value,
                            _ => null,
                        };
                        if (entries is null)
                            return false;
                        // An inline declaration default owns no unordered entries.
                        IEnumerable<string> entryIds = !client.IsUnorderedList(listMember)
                            ? entries
                            : rowId is null
                                ? Array.Empty<string>()
                                : client.GetUnorderedListEntryIds(rowId);
                        return EntriesVary(client, listMember.entryMemberId, entryIds, scope, walk);
                    }
                case DictionaryMember dictionaryMember:
                    {
                        if (scope.fixedness == Fixedness.ReadOnly)
                            return true;
                        Dictionary<string, string>? entries = body switch
                        {
                            ObjectMemberValueBase declared => declared.value,
                            ObjectMemberValue row => row.value,
                            _ => null,
                        };
                        return entries is not null
                            && (dictionaryMember.keyMemberId is string keyId && EntriesVary(client, keyId, entries.Keys, scope, walk)
                                || EntriesVary(client, dictionaryMember.entryMemberId, entries.Values, scope, walk));
                    }
                // An unsubstituted generic slot could hold an owned graph.
                case GenericMember:
                    return true;
                case DelegateMember:
                    {
                        NeoDelegateValue? target = body switch
                        {
                            DelegateMemberValueBase declared => declared.value,
                            DelegateMemberValue row => row.value,
                            _ => null,
                        };
                        return ownsReads && target is { IsClosure: false, valueId: null };
                    }
                case ActionMember:
                    {
                        NeoActionValue? action = body switch
                        {
                            ActionMemberValueBase declared => declared.value,
                            ActionMemberValue row => row.value,
                            _ => null,
                        };
                        return ownsReads
                            && action?.listeners.Exists(listener => !listener.IsClosure && listener.valueId is null) == true;
                    }
                default:
                    return false;
            }
        }

        /// <summary>
        /// Whether a fixed collection's entries vary. Only an Immutable
        /// collection's membership is fixed; each entry keeps its own storage.
        /// </summary>
        private static bool EntriesVary(
            NeoClient client,
            string entryMemberId,
            IEnumerable<string> entryIds,
            ConstantScope scope,
            ConstantWalk walk)
        {
            if (!client.TryGetMember(entryMemberId, out Member? entryMember))
                return true;
            Fixedness entryFixedness = FixednessOf(entryMember, scope.fixedness);
            var entryScope = new ConstantScope(entryFixedness, scope.ownsReads);
            foreach (string entryId in entryIds)
            {
                if (entryFixedness == Fixedness.Writable
                    || RowVaries(client, entryMember, entryId, entryScope, walk))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool RowVaries(
            NeoClient client,
            Member member,
            string valueId,
            ConstantScope scope,
            ConstantWalk walk)
        {
            if (!walk.rows.Add((valueId, scope.fixedness, scope.ownsReads)))
                return false;
            return !client.TryGetValue(valueId, out MemberValue? row)
                || DeclarationVaries(client, member, row, row.id, scope, walk);
        }

        /// <summary>
        /// Whether some value of a member's type can hold a writable row. A
        /// Class member can hold any subclass.
        /// </summary>
        private static bool TypeHoldsWritable(
            NeoClient client,
            Member member,
            Fixedness fixedness,
            ConstantWalk walk)
        {
            switch (member)
            {
                case ClassMember classMember:
                    IEnumerable<string>? classIds = classMember.DeclaredClassId is { } declaredClassId
                        ? client.ClassHierarchy.ClassAndSubclasses(declaredClassId)
                        : client.InterfaceImplementers.Implementers(classMember.DeclaredInterfaceId!);
                    if (classIds is null)
                        return true;
                    foreach (string classId in classIds)
                    {
                        if (ClassHoldsWritable(client, classId, fixedness, walk))
                            return true;
                    }
                    return false;
                case TupleMember tupleMember:
                    foreach (string id in tupleMember.elementMemberIds)
                        if (EntryTypeHoldsWritable(client, id, fixedness, walk))
                            return true;
                    return false;
                // A readonly collection's membership can change.
                case ListMember or DictionaryMember when fixedness == Fixedness.ReadOnly:
                    return true;
                case ListMember listMember:
                    return EntryTypeHoldsWritable(client, listMember.entryMemberId, fixedness, walk);
                case DictionaryMember dictionaryMember:
                    return dictionaryMember.keyMemberId is string keyId && EntryTypeHoldsWritable(client, keyId, fixedness, walk)
                        || EntryTypeHoldsWritable(client, dictionaryMember.entryMemberId, fixedness, walk);
                case GenericMember:
                    return true;
                default:
                    return false;
            }
        }

        private static bool EntryTypeHoldsWritable(
            NeoClient client,
            string entryMemberId,
            Fixedness parent,
            ConstantWalk walk)
        {
            if (!client.TryGetMember(entryMemberId, out Member? entryMember))
                return true;
            Fixedness fixedness = FixednessOf(entryMember, parent);
            return fixedness == Fixedness.Writable
                || TypeHoldsWritable(client, entryMember, fixedness, walk);
        }

        // A class this walk already entered answers no: either it found no
        // writable row, or it is still being checked and decides the result.
        private static bool ClassHoldsWritable(
            NeoClient client,
            string classId,
            Fixedness fixedness,
            ConstantWalk walk)
        {
            if (!walk.classes.Add((classId, fixedness)))
                return false;
            foreach (MergedSchemaEntry entry in ResolveMergedSchema(client, classId))
            {
                if (!client.TryGetMember(entry.memberId, out Member? child))
                    return true;
                child = NeoInterfaceDispatch.Of(client).StoredMember(child);
                if (!IsStoredConstructorMember(child))
                    continue;
                Fixedness childFixedness = FixednessOf(child, fixedness);
                if (childFixedness == Fixedness.Writable
                    || TypeHoldsWritable(client, child, childFixedness, walk))
                {
                    return true;
                }
            }
            return false;
        }

        // Initializers compile against [__this__, __root__, ...constructor].
        // A construction such as `new Bag<T>()` reads the instance's `T`.
        private static bool ReadsInstanceParameters(FunctionWithReturnType body)
        {
            var instanceParameters = new HashSet<string>(StringComparer.Ordinal);
            foreach (var parameter in body.parameters ?? Array.Empty<Variable>())
            {
                if (parameter.id != "__root__")
                    instanceParameters.Add(parameter.id);
            }
            return NeoScript.NeoScriptIrWalker.AnyPointer(
                body.instructions,
                pointer => pointer switch
                {
                    VariablePointer variable => instanceParameters.Contains(variable.variableId),
                    ValuePointer literal => HoldsUnboundMemberTarget(literal.value.value),
                    FunctionPointer { function: ClassConstructorFunction constructor } =>
                        NeoNSFunctionRuntime.ContainsGeneric(constructor.info.schemaClassInfo),
                    FunctionPointer { function: DeclaredConstructorFunction constructor } =>
                        NeoNSFunctionRuntime.ContainsGeneric(constructor.info.schemaClassInfo),
                    _ => false,
                });
        }

        /// <summary>
        /// A method group such as <c>selector: SelectTorso</c> compiles to a
        /// member target with no row; the evaluator binds it to <c>this</c>.
        /// </summary>
        private static bool HoldsUnboundMemberTarget(JToken? token)
        {
            switch (token)
            {
                case JObject obj:
                    if (obj.Count == 2
                        && obj["memberId"] is JValue { Type: JTokenType.String }
                        && obj["valueId"] is JValue { Type: JTokenType.Null })
                    {
                        return true;
                    }
                    foreach (var property in obj.Properties())
                    {
                        if (HoldsUnboundMemberTarget(property.Value))
                            return true;
                    }
                    return false;
                case JArray entries:
                    foreach (JToken entry in entries)
                    {
                        if (HoldsUnboundMemberTarget(entry))
                            return true;
                    }
                    return false;
                default:
                    return false;
            }
        }

        private static bool HasExplicitDefaultValue(Member schemaMember) =>
            MemberValueFactory.DefaultOf(schemaMember) is not null;

        /// <summary>
        /// P43 §1 — the member's <b>computed</b> default, or null when its
        /// default is literal or absent. Shared with
        /// <see cref="MemberValueFactory.CreateFromDefault"/>, which fails
        /// closed on the same signal.
        /// </summary>
        private static InitializerBody? InitializerOf(Member schemaMember) =>
            MemberValueFactory.InitializerOf(schemaMember);

        /// <summary>
        /// P43 §1.1 — evaluates a computed default (or a computed value row)
        /// and stages its product exactly the way a supplied constructor field
        /// is staged, so an initializer that builds a class graph is attached
        /// through the ordinary import funnel rather than copied.
        /// </summary>
        private static string? MaterializeInitializedValue(
            NeoClient client,
            Member member,
            MemberValueBase authored,
            List<MemberValue> rows,
            NeoTimestamp nowIso,
            NeoConstructionScope scope,
            IReadOnlyDictionary<string, NeoGenericEnvEntry> env,
            string path)
        {
            // P130 §4: this initializer's reads belong to the value it produces.
            NeoClient.ReadFrame? initializerFrame = client.EnterReadFrame();
            object? produced = scope.EvaluateInitializer(member, authored.init!, env);
            // A stored tuple's collections carry entry ids, not their entries.
            if (produced is NeoScript.RuntimeTuple tuple && scope.ExistingEvaluationContext is { } evaluation)
                produced = NeoScript.NSGetterEvaluator.ResolveStoredCollection(tuple, evaluation);
            if (produced is not null
                && (member is ListMember || member is DictionaryMember))
            {
                // A collection-typed initializer that returned an existing row
                // (rather than a fresh literal) is attached by reference; the
                // enumerate-and-materialize fallback below would otherwise copy
                // the entries' ids into brand-new scalar rows.
                NeoConstructorValueReference? backing = scope.ValueReference(produced);
                if (backing is NeoConstructorValueReference reference
                    && !string.IsNullOrEmpty(reference.valueId))
                {
                    if (reference.ownership is NeoValueOwnership ownership)
                    {
                        scope.RecordReferenceOwnership(path, ownership);
                    }
                    return Capture(reference.valueId);
                }
            }
            // An object member takes a stored box of a collection as its
            // collection type takes the collection: by reference (P127 §1.3).
            if (member is ObjectMember && produced is NeoScript.NeoBox box && IsBoxedCollection(client, box)
                && scope.ValueReference(box.Payload) is { ownership: NeoValueOwnership boxOwnership } boxReference
                && client.TryGetValue(boxOwnership, boxReference.valueId, out MemberValue? boxRow)
                && box.ValueType.Equals(boxRow.valueType))
            {
                scope.RecordReferenceOwnership(path, boxOwnership);
                return Capture(boxReference.valueId);
            }
            return Capture(MaterializeRuntimeConstructorValue(
                client,
                member,
                produced,
                rows,
                nowIso,
                scope.ValueReference,
                env,
                path,
                scope,
                preserveOptionalNull: true,
                initializerDefault: true));

            string? Capture(string? id)
            {
                client.ExitReadFrame(initializerFrame, id);
                if (id is not null && authored is MemberValue source)
                {
                    // As a literal copy does, the row names the authored one.
                    string sourceId = source.sourceValueId ?? source.id;
                    if (rows.Count > 0 && rows[rows.Count - 1].id == id)
                        rows[rows.Count - 1].sourceValueId = sourceId;
                    else if (!client.HasWritableValue(NeoValueOwnership.Session, id) || scope.IsAllocatedSessionRoot(id))
                        scope.RecordInitializerSource(path, sourceId);
                }
                if (produced is not null && id is not null && authored.changeListeners is { Count: > 0 })
                    (scope.listenerInitializers ??= new())[path] = new InitializedListenerOccurrence
                    {
                        Member = member,
                        Source = authored,
                        ValueId = id,
                    };
                return id;
            }
        }

        /// <summary>
        /// The value <paramref name="member"/>'s declaration produces, built
        /// into <paramref name="rows"/>: its initializer's product, or its
        /// literal default. See <see cref="NeoClient.ConstantDeclarationValueId"/>.
        /// </summary>
        internal static string? MaterializeDeclarationValue(
            NeoClient client,
            Member member,
            List<MemberValue> rows)
        {
            using var randomFrame = client.Random.EnterIdentity(member.id);
            var scope = new NeoConstructionScope(client, null);
            NeoTimestamp nowIso = NeoTimestamp.Now();
            string path = $"$.{member.name}";
            if (InitializerOf(member) is not null)
            {
                return MaterializeInitializedValue(
                    client,
                    member,
                    MemberValueFactory.DefaultOf(member)!,
                    rows,
                    nowIso,
                    scope,
                    NeoGenericResolution.EmptyEnv,
                    path);
            }
            MemberValue? row = CreateDefaultValueRow(
                client,
                member,
                rows,
                nowIso,
                scope,
                NeoGenericResolution.EmptyEnv,
                "$",
                member.name);
            if (row is null)
                return null;
            rows.Add(row);
            return row.id;
        }

        private static string? MaterializeRuntimeConstructorValue(
            NeoClient client,
            Member member,
            object? runtimeValue,
            List<MemberValue> rows,
            NeoTimestamp nowIso,
            Func<object?, NeoConstructorValueReference?> valueReference,
            IReadOnlyDictionary<string, NeoGenericEnvEntry> genericEnv,
            string path,
            NeoConstructionScope? scope,
            bool preserveOptionalNull = false,
            CollectionInsertion? insertion = null,
            NeoScript.LocalCollectionSelections.Materialization? selections = null,
            TupleAssignment? tupleAssignment = null,
            string? destinationId = null,
            bool initializerDefault = false,
            string? ownerId = null)
        {
            destinationId ??= tupleAssignment?.DestinationId;
            if (insertion?.Existing(member, runtimeValue, destinationId, ownerId) is { } existing)
                return existing;
            if (runtimeValue is null)
            {
                // P127 §4.2. A type parameter's `default` stores null under a reference binding.
                if (member.Requirement == NeoMemberRequirementKind.Required
                    && !(initializerDefault && DeclaresTypeParameter(client, member)))
                {
                    client.RequireStoredValue(member, null, path);
                }
                if (!preserveOptionalNull)
                    return null;
            }

            // An object slot boxes a value, and holds a class value by
            // reference as a class field does (P127 §1.2).
            // A box written over a value that owns rows takes a new row, so
            // the old one is let go with what it owned.
            string? boxId = insertion?.Destination(destinationId) is ObjectMemberValue or ArrayMemberValue
                && !insertion.KeepsBoxRow(destinationId!, runtimeValue) ? null : destinationId;
            if (member is ObjectMember objectSlot && runtimeValue is not null)
            {
                // A tuple element imports its class value below, where a rewrite may keep it.
                Func<object?, NeoConstructorValueReference?> heldReference = tupleAssignment is { } element ? element.Source : valueReference;
                if (HeldClassId(client, runtimeValue, heldReference) is not string heldClassId)
                    return MaterializeObjectBox(client, objectSlot, runtimeValue, rows, nowIso, valueReference, path, insertion, boxId);
                RequireObjectSlotHolds(client, member, member.name, new ObjectMemberValue { id = member.name, classId = heldClassId }, new NeoSlotContext(client));
            }
            if (member is ClassMember { DeclaredInterfaceId: not null }
                && runtimeValue is NeoScript.NeoBox or string or NeoScript.NeoTypeValue)
            {
                var context = insertion?.context ?? scope?.ExistingEvaluationContext ?? client.CreateGetterContext(NeoValueOwnership.Session);
                TypeInfo declared = NeoNSFunctionRuntime.TypeInfoFromBindingMember(client, member, genericEnv, new HashSet<string>());
                NeoScriptExecutor.RequireStoredInterfaceValue(declared, runtimeValue, context, member.name);
                var slot = new ObjectMember { id = member.id, name = member.name, kind = MemberKind.Object };
                return MaterializeObjectBox(client, slot, runtimeValue, rows, nowIso, valueReference, path, insertion, boxId);
            }
            if (runtimeValue is not null && member is ClassMember comparerSlot
                && NeoScript.NSGetterEvaluator.UnwrapComparer(runtimeValue) is { } runtimeComparer)
            {
                var context = insertion?.context ?? scope?.ExistingEvaluationContext ?? client.CreateGetterContext(NeoValueOwnership.Session);
                var held = NeoScript.NSGetterEvaluator.ComparerType(runtimeComparer, context);
                var required = NeoTypeBindings.FromTypeInfo(NeoNSFunctionRuntime.TypeInfoFromBindingMember(client, comparerSlot, genericEnv, new HashSet<string>()));
                if (!NeoInterfaceDispatch.Of(client).Converts(held, required))
                    throw new InvalidOperationException($"Comparer cannot be stored in '{member.name}'.");
                string comparerId = destinationId ?? NewRowId();
                var box = NeoScript.NeoBox.Of(held, runtimeComparer);
                var comparerPayload = NeoValuePayload.Boxed(runtimeComparer.StoredPayload(), held, null, Array.Empty<MemberValue>(), box);
                rows.Add(MemberValueFactory.Create(new ObjectMember { id = member.id, name = member.name, kind = MemberKind.Object }, comparerPayload, comparerId, nowIso, nowIso));
                return comparerId;
            }
            if (runtimeValue is not null && member is ClassMember or ObjectMember)
            {
                NeoConstructorValueReference? source = tupleAssignment is { } assignment
                    ? assignment.Reference(runtimeValue) : valueReference(runtimeValue);
                if (source is null || string.IsNullOrEmpty(source.Value.valueId))
                {
                    throw new InvalidOperationException(
                        member is ClassMember { DeclaredInterfaceId: not null }
                            ? $"Stored interface field '{member.name}' requires an authored class value; store a List explicitly."
                            : $"Class constructor field '{member.name}' is not backed by a Neo value.");
                }
                // Detached children are authored classes whose rows are staged
                // by valueReference and published with the completed graph.
                if (member is ClassMember { DeclaredInterfaceId: not null }
                    && runtimeValue is not NeoScript.NeoScriptObject
                    && (!client.TryGetValue(source.Value.ownership ?? NeoValueOwnership.Session, source.Value.valueId, out MemberValue? sourceRow)
                        || string.IsNullOrEmpty(sourceRow.classId)))
                {
                    throw new InvalidOperationException(
                        $"Stored interface field '{member.name}' requires an authored class value; store a List explicitly.");
                }
                // Ownership import is deliberately deferred until the entire
                // staged constructor graph has passed schema/shape validation.
                // PrepareConstructedGraph then applies the same ordinary
                // parentless-attach / already-owned rejection rule used by
                // generated C# constructors and normal assignments.
                if (source.Value.ownership is NeoValueOwnership ownership)
                {
                    scope?.RecordReferenceOwnership(path, ownership);
                }
                insertion?.ClaimClass(source.Value.valueId);
                return source.Value.valueId;
            }

            string? retainedTupleId = member is TupleMember ? tupleAssignment?.ExistingTupleId : null;
            string valueId = retainedTupleId ?? (member is TupleMember ? destinationId : null) ?? NewRowId();
            bool bindAlias = insertion?.Reserve(member, runtimeValue) == true;
            NeoScript.LocalCollectionSelections.Occurrence? occurrence = member is LookupMember lookup && runtimeValue is not null && selections is not null
                ? NeoScript.LocalCollectionSelections.Capture(selections.Plan, selections.Ownership, valueId,
                    lookup, runtimeValue, selections.Context, genericEnv) : null;
            object? payload = occurrence is not null ? Array.Empty<string>() : ComputeRuntimeConstructorPayload(
                client,
                member,
                runtimeValue,
                rows,
                nowIso,
                valueReference,
                genericEnv,
                path,
                scope,
                insertion, selections, member is TupleMember ? tupleAssignment : null,
                member is TupleMember ? destinationId : null,
                initializerDefault,
                ownerId: valueId);
            MemberValue row = MemberValueFactory.Create(
                member,
                payload,
                valueId,
                nowIso,
                nowIso);
            if (retainedTupleId is not null)
                row = tupleAssignment!.Value.ReplaceTuple(row, member);
            rows.Add(row);
            if (occurrence is not null)
                occurrence.Row = (ArrayMemberValue)row;
            if (bindAlias)
                insertion!.Publish(member, runtimeValue, row);
            else
                insertion?.Copied(runtimeValue, valueId);
            return valueId;
        }

        /// <summary>
        /// The <b>value</b> half of
        /// <see cref="MaterializeRuntimeConstructorValue"/>: turns one
        /// generated-C# constructor value into the payload its member's value
        /// row stores, appending every child row that payload references to
        /// <paramref name="rows"/>.
        ///
        /// <para>Split out from row creation because P49 §4.4's call-site
        /// initializer block does not mint a row — it writes through the target
        /// a <c>this.X = …</c> assignment resolves to, which owns the row's id
        /// and lifecycle. That path still needs the enum option ids, the lookup
        /// ids and the entry rows a List or Dictionary value expands into, so
        /// the computation is shared rather than reimplemented: the member-wise
        /// factory and the declared-constructor seam cannot drift on what a
        /// generated value means.</para>
        /// </summary>
        private static object? ComputeRuntimeConstructorPayload(
            NeoClient client,
            Member member,
            object? runtimeValue,
            List<MemberValue> rows,
            NeoTimestamp nowIso,
            Func<object?, NeoConstructorValueReference?> valueReference,
            IReadOnlyDictionary<string, NeoGenericEnvEntry> genericEnv,
            string path,
            NeoConstructionScope? scope,
            CollectionInsertion? insertion = null,
            NeoScript.LocalCollectionSelections.Materialization? selections = null,
            TupleAssignment? tupleAssignment = null,
            string? destinationId = null,
            bool initializerDefault = false,
            string? ownerId = null)
        {
            destinationId ??= tupleAssignment?.DestinationId;
            NeoValuePayload? wrappedPayload = runtimeValue
                is INeoValuePayloadProvider provider
                    ? provider.ToNeoValuePayload()
                    : null;
            object? suppliedValue = wrappedPayload?.value ?? runtimeValue;
            if (suppliedValue is null && member.Requirement == NeoMemberRequirementKind.Required
                && !(initializerDefault && DeclaresTypeParameter(client, member)))
            {
                client.RequireStoredValue(member, null, path);
            }
            bool materializeExplicitNull = suppliedValue is null;
            object? payload = suppliedValue;
            if (materializeExplicitNull)
            {
                // A null optional field is normally omitted. Once it appears
                // inside a collection, however, it is a real element and must
                // become the correctly typed null row (including Array/Object
                // rows for enum, lookup, nested list, and nested dictionary
                // entries) so list positions and dictionary keys are stable.
                payload = null;
            }
            else if (member is VariantMember && suppliedValue is NeoVariantReference variant)
            {
                payload = variant.ToStoredValue();
            }
            else if (member is TupleMember tupleMember)
            {
                // A whole assignment copies the lists of a tuple read from a slot. A
                // literal's lists move only out of the collection it replaces, and
                // a slot reads a boxed tuple back as the box, so its lists move too.
                if (insertion is { ReplacesCollection: true } && suppliedValue is NeoScript.RuntimeTuple entry)
                {
                    RefuseOwnedTupleCollections(client, entry, insertion.context, insertion.ownership, null,
                        insertion.Replacing, insertion.Replacing, boxed: insertion.boxedRefusal is not null);
                    if (insertion.boxedRefusal is null)
                        suppliedValue = NeoScript.NSGetterEvaluator.ResolveStoredCollection(entry, insertion.context);
                }
                int count = suppliedValue switch
                {
                    NeoScript.RuntimeTuple tuple => tuple.Count,
                    System.Runtime.CompilerServices.ITuple tuple => tuple.Length,
                    _ => throw new InvalidOperationException($"Tuple field '{path}' requires a tuple value."),
                };
                if (count != tupleMember.elementMemberIds.Length)
                    throw new InvalidOperationException($"Tuple field '{path}' requires {tupleMember.elementMemberIds.Length} elements, received {count}.");
                var previous = insertion?.Destination(destinationId) as ArrayMemberValue;
                var ids = new string[count];
                for (int index = 0; index < count; index++)
                {
                    string memberId = tupleMember.elementMemberIds[index];
                    if (!client.TryGetMember(memberId, out Member? declaredElement))
                        throw new InvalidOperationException($"Tuple field '{path}' references missing element '{memberId}'.");
                    Member element = NeoGenericResolution.SubstituteMember(client, declaredElement, genericEnv);
                    object? item = suppliedValue is NeoScript.RuntimeTuple runtimeTuple
                        ? runtimeTuple[index] : ((System.Runtime.CompilerServices.ITuple)suppliedValue)[index];
                    if (item is null && initializerDefault && HoldsTypeArgumentDefault(client, member, declaredElement))
                    {
                        element = element.ShallowClone();
                        element.DeclaredRequirement = NeoMemberRequirementKind.Optional;
                    }
                    ids[index] = MaterializeRuntimeConstructorValue(client, element, item, rows, nowIso, valueReference, genericEnv,
                        $"{path}.Item{index + 1}", scope, preserveOptionalNull: true, insertion, selections,
                        tupleAssignment?.Element(index),
                        previous?.value is { } prior && index < prior.Length ? prior[index] : null,
                        ownerId: ownerId)
                        ?? throw new InvalidOperationException($"Tuple field '{path}' did not materialize element {index + 1}.");
                }
                payload = ids;
            }
            else if (member is ListMember listMember)
            {
                if (insertion is not null)
                    suppliedValue = NeoScript.NSGetterEvaluator.CurrentInsertionList(suppliedValue)!;
                if (!client.TryGetMember(
                        listMember.entryMemberId,
                        out Member? entryMember))
                {
                    throw new InvalidOperationException(
                        $"List constructor field '{member.name}' references missing entry member '{listMember.entryMemberId}'.");
                }
                entryMember = NeoGenericResolution.SubstituteMember(
                    client,
                    entryMember,
                    genericEnv);
                var ids = new List<string>();
                string[]? sourceIds = null;
                NeoConstructorValueReference? collectionSource = suppliedValue is not null && ConstructorCollectionOrigins.TryGetValue(suppliedValue, out var origin)
                    ? new NeoConstructorValueReference(origin.valueId, origin.ownership)
                    : valueReference(suppliedValue);
                if (client.IsUnorderedList(listMember)
                    && collectionSource is { } source && source.ownership is NeoValueOwnership sourceOwnership
                    && client.TryGetValue(sourceOwnership, source.valueId, out ArrayMemberValue? _))
                    sourceIds = new List<string>(client.GetUnorderedListEntryIds(source.valueId)).ToArray();
                if (suppliedValue is System.Collections.IEnumerable enumerable
                    && suppliedValue is not string)
                {
                    foreach (object? item in enumerable)
                    {
                        string? id = MaterializeRuntimeConstructorValue(
                            client,
                            entryMember,
                            item,
                            rows,
                            nowIso,
                            valueReference,
                            genericEnv,
                            $"{path}[{ids.Count}]",
                            scope,
                            preserveOptionalNull: true, insertion, selections,
                            ownerId: ownerId);
                        if (id is null)
                        {
                            throw new InvalidOperationException(
                                $"List constructor field '{member.name}' failed to materialize an entry.");
                        }
                        // Replaying a row-backed collection copies scalar
                        // entries too. Keep their source identity so unordered
                        // overlays match the materialized entry instead of
                        // adding a second virtual copy of the same value.
                        if (sourceIds is not null && ids.Count < sourceIds.Length
                            && rows.Count > 0 && rows[rows.Count - 1].id == id
                            && client.TryGetValue(collectionSource!.Value.ownership!.Value,
                                sourceIds[ids.Count], out MemberValue? original))
                            rows[rows.Count - 1].sourceValueId = original.sourceValueId ?? original.id;
                        ids.Add(id);
                    }
                }
                else
                {
                    throw new InvalidOperationException(
                        $"List constructor field '{member.name}' requires a collection value.");
                }
                payload = ids.ToArray();
            }
            else if (member is DictionaryMember dictionaryMember)
            {
                if (dictionaryMember.KeyKind == NeoDictionaryKeyKind.Value
                    && suppliedValue is INeoCollectionView
                    {
                        CollectionNode: NeoMemberDictionary { member: DictionaryMember { KeyKind: NeoDictionaryKeyKind.Value }, value: not null } sourceMap
                    } view)
                {
                    if (view.CollectionClient != client)
                        throw new InvalidOperationException("Cannot construct a dictionary from another Neo client.");
                    // Copy the physical graph, including any keys hidden by its comparer.
                    var copy = client.CopyCollectionPayload(sourceMap, insertion?.ownership ?? NeoValueOwnership.Session);
                    rows.AddRange(copy.valueRows);
                    return copy;
                }
                if (!client.TryGetMember(
                        dictionaryMember.entryMemberId,
                        out Member? entryMember))
                {
                    throw new InvalidOperationException(
                        $"Dictionary constructor field '{member.name}' references missing entry member '{dictionaryMember.entryMemberId}'.");
                }
                entryMember = NeoGenericResolution.SubstituteMember(
                    client,
                    entryMember,
                    genericEnv);
                if (!TryEnumerateConstructorDictionary(
                        suppliedValue!,
                        out IEnumerable<NeoGeneratedConstructorDictionaryEntry>?
                            dictionaryEntries))
                {
                    throw new InvalidOperationException(
                        $"Dictionary constructor field '{member.name}' requires a dictionary value.");
                }
                Member? keyMember = DictionaryKeyMember(client, dictionaryMember, genericEnv);
                // ResolveStoredCollection resolves the values but keeps the row ids
                // as slots. RuntimeDictionary already yields the actual keys.
                var keySource = suppliedValue is NeoScript.RuntimeDictionary ? null : ConstructorCollectionOrigin(suppliedValue!);
                Member? sourceKey = keySource?.CollectionMember(client) is DictionaryMember { KeyKind: NeoDictionaryKeyKind.Value } sourceDictionary
                    && client.TryGetReplayReference(keySource.valueId, out var sourceRow, keySource.ownership)
                    ? client.TryResolveDictionaryKeyMember(sourceDictionary, sourceRow) : null;
                var keyContext = sourceKey is null ? null
                    : insertion?.context ?? selections?.Context ?? scope?.EvaluationContext ?? client.CreateGetterContext(keySource!.ownership);
                var ids = new Dictionary<string, string>();
                foreach (NeoGeneratedConstructorDictionaryEntry pair in
                         dictionaryEntries)
                {
                    object? keyValue = pair.Key;
                    if (sourceKey is not null && keyValue is string slot)
                    {
                        var storage = client.ChildOwnership(sourceKey, keySource!.ownership);
                        if (!client.TryGetReplayReference(slot, out var keyRow, storage) || keyRow is not { IsRemoved: false })
                            throw new InvalidOperationException($"Dictionary constructor field '{member.name}' references missing key '{slot}'.");
                        keyValue = NeoScript.NSGetterEvaluator.ResolveStoredCollection(
                            NeoScript.NSGetterEvaluator.ResolveValueIfId(slot, keyContext!, storage, sourceKey), keyContext!);
                    }
                    if (keyValue is null)
                        throw new InvalidOperationException($"Dictionary constructor field '{member.name}' contains a null key.");
                    string key = (keyMember is null
                        ? NeoScriptValueMarshaller.EnumOptionId(keyValue) ?? keyValue.ToString()
                        : MaterializeRuntimeConstructorValue(client, keyMember, keyValue, rows, nowIso, valueReference,
                            genericEnv, $"{path}.Keys[{ids.Count}]", scope, insertion: insertion, selections: selections))
                        ?? throw new InvalidOperationException($"Dictionary constructor field '{member.name}' contains an invalid key.");
                    string? id = MaterializeRuntimeConstructorValue(
                        client,
                        entryMember,
                        pair.Value,
                        rows,
                        nowIso,
                        valueReference,
                        genericEnv,
                        $"{path}[{key}]",
                        scope,
                        preserveOptionalNull: true, insertion, selections,
                        ownerId: ownerId);
                    if (id is null)
                    {
                        throw new InvalidOperationException(
                            $"Dictionary constructor field '{member.name}' failed to materialize key '{key}'.");
                    }
                    if (!ids.TryAdd(key, id))
                        throw new InvalidOperationException($"Dictionary constructor field '{member.name}' contains a duplicate key.");
                }
                payload = ids;
            }
            else if (member is EnumMember enumMember)
            {
                payload = ConstructorEnumOptionIds(
                    suppliedValue!, enumMember);
            }
            else if (member is LookupMember lookupMember)
            {
                payload = ConstructorLookupIds(
                    suppliedValue!, lookupMember, scope?.ExistingEvaluationContext ?? selections?.Context, genericEnv);
            }
            else if (member is DialogueLookupMember dialogueMember)
            {
                payload = ConstructorDialogueIds(
                    suppliedValue!, dialogueMember);
            }
            else
            {
                payload = NormalizeGeneratedConstructorScalar(
                    client,
                    member,
                    suppliedValue);
            }

            var comparer = wrappedPayload?.comparer;
            if (comparer is null && member is SetMember or DictionaryMember && suppliedValue is not null)
            {
                var comparerContext = insertion?.context ?? scope?.ExistingEvaluationContext ?? selections?.Context;
                if (comparerContext is null && (suppliedValue is NeoScript.RuntimeDictionary or NeoScript.RuntimeSet
                    || ConstructorCollectionOrigin(suppliedValue) is not null))
                    comparerContext = scope?.EvaluationContext ?? client.CreateGetterContext(NeoValueOwnership.Session);
                if (comparerContext is not null)
                    comparer = NeoScript.NSGetterEvaluator.WriteCollectionComparer(suppliedValue, null,
                        insertion?.ownership ?? comparerContext.valueOwnership, comparerContext, valueReference, member.id);
            }

            if (wrappedPayload is not null || comparer is not null)
                payload = new NeoValuePayload(payload, wrappedPayload?.classId, wrappedPayload?.valueRows) { comparer = comparer };

            if (payload is NeoValuePayload finalWrappedPayload)
            {
                rows.AddRange(finalWrappedPayload.valueRows);
            }
            return payload;
        }

        private static string[] ConstructorEnumOptionIds(
            object runtimeValue,
            EnumMember member)
        {
            if (NeoScriptValueMarshaller.EnumOptionId(runtimeValue) is string optionId)
            {
                return new[] { optionId };
            }
            if (runtimeValue is not System.Collections.IEnumerable values)
            {
                throw new InvalidOperationException(
                    $"Enum constructor field '{member.name}' requires an enum option or option collection.");
            }
            var optionIds = new List<string>();
            foreach (object? value in values)
            {
                string? id = NeoScriptValueMarshaller.EnumOptionId(value);
                if (string.IsNullOrEmpty(id))
                {
                    throw new InvalidOperationException(
                        $"Enum constructor field '{member.name}' contains an invalid option.");
                }
                optionIds.Add(id!);
            }
            string[] result = optionIds.ToArray();
            ValidateConstructorSelectionCardinality(
                result,
                member.Selection == NeoMemberSelectionKind.Multi,
                member.name,
                "Enum");
            return result;
        }

        private static Member? DictionaryKeyMember(NeoClient client, DictionaryMember dictionary,
            IReadOnlyDictionary<string, NeoGenericEnvEntry> env)
        {
            if (dictionary.KeyKind != NeoDictionaryKeyKind.Value)
                return null;
            if (dictionary.keyMemberId is not string id || !client.TryGetMember(id, out Member? key))
                throw new InvalidOperationException($"Dictionary '{dictionary.id}' references missing key member '{dictionary.keyMemberId}'.");
            return NeoGenericResolution.SubstituteMember(client, key, env);
        }

        internal static bool TryEnumerateConstructorDictionary(
            object value,
            out IEnumerable<NeoGeneratedConstructorDictionaryEntry> entries)
        {
            if (value is INeoGeneratedConstructorDictionary generated)
            {
                entries = generated.EnumerateGeneratedConstructorEntries();
                return true;
            }
            if (value is System.Collections.IDictionary dictionary)
            {
                entries = EnumerateNonGenericConstructorDictionary(dictionary);
                return true;
            }
            if (value is System.Collections.IEnumerable enumerable
                && dictionaryReaders.GetOrAdd(value.GetType(), CreateDictionaryReader) is { } read)
            {
                entries = read(enumerable);
                return true;
            }

            entries = Array.Empty<NeoGeneratedConstructorDictionaryEntry>();
            return false;
        }

        private static IEnumerable<NeoGeneratedConstructorDictionaryEntry>
            EnumerateNonGenericConstructorDictionary(
                System.Collections.IDictionary dictionary)
        {
            foreach (System.Collections.DictionaryEntry pair in dictionary)
            {
                yield return new NeoGeneratedConstructorDictionaryEntry(
                    dictionary is NeoScript.RuntimeDictionary runtime ? runtime.RuntimeKey((string)pair.Key) : pair.Key,
                    pair.Value);
            }
        }

        // Foreign IReadOnlyDictionary implementations have no non-generic API.
        // Close one typed enumerator per implementation, never reflect over each pair.
        private delegate IEnumerable<NeoGeneratedConstructorDictionaryEntry> DictionaryReader(System.Collections.IEnumerable source);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, DictionaryReader?> dictionaryReaders = new();

        private static DictionaryReader? CreateDictionaryReader(Type type)
        {
            foreach (Type contract in type.GetInterfaces())
            {
                if (!contract.IsGenericType)
                    continue;
                Type definition = contract.GetGenericTypeDefinition();
                if (definition != typeof(IEnumerable<>))
                    continue;
                Type pair = contract.GetGenericArguments()[0];
                if (pair.IsGenericType && pair.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
                    return (DictionaryReader)typeof(NeoGeneratedTypesSupport)
                        .GetMethod(nameof(ReadDictionary), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                        .MakeGenericMethod(pair.GetGenericArguments()).CreateDelegate(typeof(DictionaryReader));
            }
            return null;
        }

        [UnityEngine.Scripting.Preserve]
        private static IEnumerable<NeoGeneratedConstructorDictionaryEntry> ReadDictionary<TKey, TValue>(System.Collections.IEnumerable source)
        {
            foreach (var pair in (IEnumerable<KeyValuePair<TKey, TValue>>)source)
                yield return new NeoGeneratedConstructorDictionaryEntry(pair.Key, pair.Value);
        }

        internal static Member LocalSelectionDescriptor(TypeInfo target)
        {
            // P127 §12.1: the descriptor is the target's own interned view, so it
            // is exact by construction; a Lookup bound to a collection declares no
            // type (Declared throws) and an open target has no closed binding
            // (FromTypeInfo throws), as main's exported-descriptor lookup refused both.
            Member member = NeoTypeBindingViews.View(NeoTypeBindings.FromTypeInfo(NeoTypeRules.Declared(target)));
            if (member is not (ListMember or DictionaryMember))
                throw new InvalidOperationException("Local Reference target has no exact collection descriptor in the export.");
            return member;
        }

        internal static string MaterializeLocalSelection(NeoWritePlan plan, Member member, object? value,
            NeoScript.NSGetterEvaluator.Context context)
        {
            var rows = new List<MemberValue>();
            string id = MaterializeRuntimeConstructorValue(context.client, member, value, rows, NeoTimestamp.Now(),
                item =>
                {
                    var source = NeoScript.NSGetterEvaluator.ConstructorReferenceOf(item, context);
                    return source is null ? null : new NeoConstructorValueReference(
                        NeoScriptExecutor.ImportClassValueReference(plan, context.client, NeoValueOwnership.Session,
                            source.Value.valueId, context), NeoValueOwnership.Session);
                }, NeoGenericResolution.EmptyEnv, member.name, null)
                ?? throw new InvalidOperationException("A local collection Reference requires a non-null target.");
            // P127 §12.1: the target is a root its descriptor types, placed like a constructor argument's.
            List<MemberValue>? imports = NeoTypeSources.PlaceConstructedArgument(context.client, id, member, rows);
            foreach (MemberValue row in rows)
                plan.Set(NeoValueOwnership.Session, row);
            if (imports is not null)
            {
                foreach (MemberValue import in imports)
                    plan.Set(NeoValueOwnership.Session, import);
            }
            return id;
        }

        internal static string[] ConstructorLookupIds(
            object runtimeValue,
            LookupMember member,
            NeoScript.NSGetterEvaluator.Context? context = null,
            IReadOnlyDictionary<string, NeoGenericEnvEntry>? genericEnv = null)
        {
            // A Reference to a collection selects its backing row, not its
            // entries. Evaluator collections carry that identity in the context;
            // generated collection views already expose it through LookupValueId.
            if (context is not null
                && member.Selection != NeoMemberSelectionKind.Multi
                && LookupValueId(runtimeValue) is null
                && NeoScript.NSGetterEvaluator.FindRowReference(runtimeValue, context) is { } collection
                && NeoReferenceTypes.SlotTypeInfo(context.client, member, genericEnv)
                    is ReferenceTypeInfo { targetTypeInfo: { } target }
                && target.type is MemberKind.List or MemberKind.Set or MemberKind.Dictionary or MemberKind.Lookup)
            {
                NeoScript.NSGetterEvaluator.AssertReferencedRow(
                    new NeoScript.NSSlotReference(collection.valueId, null, target, member.id), context);
                return new[] { collection.valueId };
            }
            var ids = ConstructorReferenceIds(
                runtimeValue,
                value => LookupValueId(value),
                "Lookup",
                member.name);
            ValidateConstructorSelectionCardinality(
                ids,
                member.Selection == NeoMemberSelectionKind.Multi,
                member.name,
                "Lookup");
            return ids;
        }

        /// <summary>The value id a Lookup constructor argument selects, or null.</summary>
        private static string? LookupValueId(object? value) => value switch
        {
            NeoScript.NSSlotReference reference => reference.TargetId,
            NeoReference reference => reference.TargetId,
            INeoCollectionView { CollectionNode: { value: { } row } } => row.id,
            NeoLookupSelection selection => selection.valueId,
            INeoValueReference reference => reference.valueId,
            string id => id,
            _ => null,
        };

        private static string[] ConstructorDialogueIds(
            object runtimeValue,
            DialogueLookupMember member)
        {
            var ids = ConstructorReferenceIds(
                runtimeValue,
                value => value switch
                {
                    NeoDialogueReference reference => reference.Id,
                    string id => id,
                    _ => null,
                },
                "DialogueLookup",
                member.name);
            ValidateConstructorSelectionCardinality(
                ids,
                member.Selection == NeoMemberSelectionKind.Multi,
                member.name,
                "DialogueLookup");
            return ids;
        }

        private static string[] ConstructorReferenceIds(
            object runtimeValue,
            Func<object?, string?> valueId,
            string kind,
            string memberName)
        {
            string? singleId = valueId(runtimeValue);
            if (!string.IsNullOrEmpty(singleId))
                return new[] { singleId! };
            if (runtimeValue is string
                || runtimeValue is not System.Collections.IEnumerable values)
            {
                throw new InvalidOperationException(
                    $"{kind} constructor field '{memberName}' requires a reference or reference collection.");
            }
            var ids = new List<string>();
            foreach (object? value in values)
            {
                string? id = valueId(value);
                if (string.IsNullOrEmpty(id))
                {
                    throw new InvalidOperationException(
                        $"{kind} constructor field '{memberName}' contains an unbound reference.");
                }
                ids.Add(id!);
            }
            return ids.ToArray();
        }

        private static void ValidateConstructorSelectionCardinality(
            string[] ids,
            bool allowsMultiple,
            string memberName,
            string kind)
        {
            if (!allowsMultiple && ids.Length != 1)
            {
                throw new InvalidOperationException(
                    $"{kind} constructor field '{memberName}' requires exactly one selection.");
            }
        }

        private static object? NormalizeGeneratedConstructorScalar(
            NeoClient client,
            Member member,
            object? value)
        {
            switch (member)
            {
                case SpriteMember sprite when value is Sprite unitySprite:
                    return SpriteValue(
                        client,
                        unitySprite,
                        sprite.templateId,
                        sprite.name);
                case AudioMember audio when value is AudioClip unityAudio:
                    return AudioValue(
                        client,
                        unityAudio,
                        audio.templateId,
                        audio.name);
                case DecimalMember when value is double or float or int or long or short:
                    return NeoScript.NSGetterEvaluator.CoerceDecimalOperand(
                        value,
                        $"constructor field '{member.name}'");
                default:
                    return value;
            }
        }

        // Scripts and replays build rows by the thousand, and a random GUID
        // for each costs a system call. A row keeps the head of one GUID
        // drawn per process and counts in its last 48 bits. The id has a
        // UUIDv4's shape without its per-id randomness: it is unique in the
        // process by its count and across processes by the 74 random bits of
        // its head.
        private static readonly string RowIdHead = Guid.NewGuid().ToString().Substring(0, 24);
        private static long rowIdCount;

        /// <summary>A fresh id for a row a client constructs.</summary>
        internal static string NewRowId()
        {
            long count = System.Threading.Interlocked.Increment(ref rowIdCount);
            return IdAt(count);
        }
        private static string IdAt(long count)
        {
            return string.Create(36, count, static (id, value) =>
            {
                RowIdHead.AsSpan().CopyTo(id);
                for (int index = 35; index >= 24; index--)
                {
                    id[index] = "0123456789abcdef"[(int)(value & 0xF)];
                    value >>= 4;
                }
            });
        }

        /// <param name="path">
        /// This row's ROOT-ANCHORED dotted path — the same
        /// <c>{root.classId}</c> / <c>{path}.{schemaKey}</c> /
        /// <c>{path}[{index}]</c> / <c>{path}[{key}]</c> scheme
        /// <see cref="PrepareConstructedGraph"/> builds. Every ownership key an
        /// initializer records has to be keyed this way or the preflight misses
        /// it and falls back to guessing the ownership from the client, which
        /// re-parents an existing shadowed row instead of cloning it.
        /// </param>
        private static ObjectMemberValue CreateWritableClassValueRow(
            NeoClient client,
            string classId,
            Dictionary<string, string>? providedValue,
            List<MemberValue> rows,
            NeoTimestamp nowIso,
            NeoConstructionScope scope,
            string path,
            IReadOnlyDictionary<string, TypeBinding>? classArguments = null,
            RuntimeClassPlan? classPlan = null,
            bool requireCompleteDefault = false,
            (ObjectMemberValue row, bool usesOwnBindings)? declarationRoot = null)
        {
            if (!scope.EnterClass(classId))
            {
                throw new InvalidOperationException(
                    $"Recursive default class value creation detected for class '{classId}'.");
            }
            var previousReceiver = scope.initializerReceiver;
            try
            {
                // The row takes the caller's fresh dictionary as its own.
                Dictionary<string, string> value = providedValue ?? new Dictionary<string, string>();
                var row = new ObjectMemberValue
                {
                    id = NewRowId(),
                    createdAt = nowIso,
                    updatedAt = nowIso,
                    value = value,
                    classId = classId,
                };
                scope.initializerReceiver = row;
                client.BindReplayDefaultClass(row, rows);

                RuntimeClassPlan resolvedClassPlan = classPlan
                    ?? ResolveRuntimeClassPlan(client, classId, classArguments: classArguments);
                IReadOnlyDictionary<string, NeoGenericEnvEntry> env = resolvedClassPlan.genericEnv;
                foreach (var (entry, member) in resolvedClassPlan.stored)
                {
                    if (value.ContainsKey(entry.schemaKey) || declarationRoot?.row.value?.ContainsKey(entry.schemaKey) == true)
                        continue;
                    var memberEnv = member.ownerEnvironment ?? env;
                    // A declaration's own root keeps direct authored bindings.
                    if (declarationRoot?.usesOwnBindings == true && member.valueId is not null)
                        continue;
                    // Every instance shares a constant's declaration value.
                    if (env.Count == 0 && IsConstantMember(client, member))
                        continue;

                    using var replayMember = client.BeginReplayDefaultMember(value, entry.schemaKey, member, rows);

                    // P43 §1 / §8 — an init-backed default is EVALUATED here
                    // rather than read, so a runtime-constructed instance gets
                    // what the initializer produces now instead of a value
                    // baked at the last push. It also materializes regardless
                    // of `required`: an initializer is an explicit statement
                    // that this member has a value, which is exactly the
                    // signal also carried by an explicit literal default.
                    var authored = MemberValueFactory.DefaultOf(member);
                    if (authored?.init is not null)
                    {
                        string? initValueId = MaterializeInitializedValue(
                            client,
                            member,
                            authored,
                            rows,
                            nowIso,
                            scope,
                            env,
                            $"{path}.{entry.schemaKey}");
                        if (initValueId is not null)
                        {
                            value[entry.schemaKey] = initValueId;
                        }
                    }
                    else if (authored is not null)
                    {
                        var defaultRow = CreateDefaultValueRow(
                            client,
                            member,
                            rows,
                            nowIso,
                            scope,
                            memberEnv,
                            path,
                            entry.schemaKey);
                        if (defaultRow is not null)
                        {
                            rows.Add(defaultRow);
                            value[entry.schemaKey] = defaultRow.id;
                        }
                    }
                    if (requireCompleteDefault
                        && member.Requirement == NeoMemberRequirementKind.Required
                        && !value.ContainsKey(entry.schemaKey))
                    {
                        throw new InvalidOperationException(
                            $"Class default '{path}' is missing required member '{entry.schemaKey}'/'{entry.memberId}'.");
                    }
                }

                return row;
            }
            finally
            {
                scope.initializerReceiver = previousReceiver;
                scope.ExitClass(classId);
            }
        }

        /// <summary>
        /// Runtime construction never supplies an Immutable value: each instance
        /// evaluates its declared initializer, served by its P75 replay.
        /// </summary>
        private static bool RejectsImmutableMember(NeoClient client, Member member) =>
            member.Storage == NeoMemberStorage.Immutable
            && !client.IsReplayingVirtualInstance;

        private static IList<MergedSchemaEntry> ResolveMergedSchema(
            NeoClient client,
            string classId,
            IReadOnlyDictionary<string, TypeBinding>? classArguments = null,
            IReadOnlyDictionary<string, NeoGenericEnvEntry>? genericEnv = null)
        {
            ConstructorSchemaCache cache = ConstructorSchemaCaches.GetOrCreateValue(
                client);
            if (classArguments is null)
            {
                lock (cache.gate)
                {
                    if (cache.mergedSchemas.TryGetValue(
                            classId,
                            out IList<MergedSchemaEntry>? cached))
                    {
                        return cached;
                    }
                }
            }
            if (!client.TryGetClass(classId, out NeoSchemaClass? schemaClass))
            {
                throw new InvalidOperationException(
                    $"Cannot create default class value for missing class '{classId}'.");
            }
            if (schemaClass.IsAbstract)
            {
                throw new InvalidOperationException(
                    $"Cannot create default class value for abstract class '{schemaClass.name}'.");
            }
            // Instantiability: every param must be bound by the chain OR the
            // owning slot's constructed arguments — `GenericTest<Color>` is
            // instantiable even though the named class is open
            // (specs/class-generics.md §3.4).
            string? unboundParamId = NeoGenericResolution.FirstUnboundParamId(
                genericEnv ?? ResolveRuntimeInstanceEnv(client, classId, classArguments));
            if (unboundParamId is not null)
            {
                throw new InvalidOperationException(
                    $"Cannot create default class value for open generic class '{schemaClass.name}': generic param '{unboundParamId}' is unbound — every generic param must be bound before instantiation (specs/class-generics.md Decision 6).");
            }
            IList<MergedSchemaEntry> resolved =
                NeoSchemaClassInheritance.MergeInstanceSchema(
                client.ResolveClassInheritanceChain(classId),
                id => client.TryGetMember(id, out Member? member)
                    ? member
                    : null);
            if (classArguments is null)
            {
                lock (cache.gate)
                {
                    cache.mergedSchemas[classId] = resolved;
                }
            }
            return resolved;
        }

        internal static IReadOnlyDictionary<string, NeoGenericEnvEntry>
            ResolveRuntimeInstanceEnv(
            NeoClient client,
            string classId,
            IReadOnlyDictionary<string, TypeBinding>? classArguments,
            IReadOnlyDictionary<string, NeoGenericEnvEntry>? ownerEnv = null)
        {
            if (classArguments is not null)
            {
                return NeoGenericResolution.ResolveInstanceEnv(
                    client,
                    classId,
                    classArguments,
                    ownerEnv);
            }
            ConstructorSchemaCache cache = ConstructorSchemaCaches.GetOrCreateValue(
                client);
            lock (cache.gate)
            {
                if (cache.genericEnvironments.TryGetValue(
                        classId,
                        out IReadOnlyDictionary<string, NeoGenericEnvEntry>? cached))
                {
                    return cached;
                }
            }
            IReadOnlyDictionary<string, NeoGenericEnvEntry> resolved =
                NeoGenericResolution.ResolveInstanceEnv(
                    client,
                    classId,
                    classArguments: null);
            lock (cache.gate)
            {
                cache.genericEnvironments[classId] = resolved;
            }
            return resolved;
        }

        internal static RuntimeClassPlan ResolveRuntimeClassPlan(
            NeoClient client,
            string classId,
            IReadOnlyDictionary<string, NeoGenericEnvEntry>?
                knownGenericEnv = null,
            IReadOnlyDictionary<string, TypeBinding>? classArguments = null)
        {
            if (classArguments?.Count == 0)
                classArguments = null;
            ConstructorSchemaCache cache = ConstructorSchemaCaches.GetOrCreateValue(
                client);
            if (classArguments is null)
            {
                lock (cache.gate)
                {
                    if (cache.classPlans.TryGetValue(
                            classId,
                            out RuntimeClassPlan? cached))
                    {
                        return cached;
                    }
                }
            }

            var argumentsKey = new GenericBindingsKey(classArguments);
            if (classArguments is not null)
            {
                lock (cache.gate)
                    if (cache.constructedClassPlans.TryGetValue((classId, argumentsKey), out var cached))
                        return cached;
                argumentsKey = argumentsKey.Snapshot();
                classArguments = argumentsKey.Bindings;
            }

            IReadOnlyDictionary<string, NeoGenericEnvEntry> genericEnv =
                knownGenericEnv ?? ResolveRuntimeInstanceEnv(
                    client,
                    classId,
                    classArguments);
            IList<MergedSchemaEntry> schema = ResolveMergedSchema(
                client,
                classId,
                classArguments,
                genericEnv);
            var schemaByKey = new Dictionary<string, MergedSchemaEntry>(
                schema.Count);
            var membersBySchemaKey = new Dictionary<string, Member>(schema.Count);
            bool closed = genericEnv.Count > 0
                && NeoGenericResolution.FirstUnboundParamId(genericEnv) is null;
            var stored = new List<(MergedSchemaEntry, Member)>();
            int defaultedMemberCount = 0;
            foreach (MergedSchemaEntry entry in schema)
            {
                if (!schemaByKey.TryAdd(entry.schemaKey, entry))
                {
                    throw new InvalidOperationException(
                        $"Class constructor schema for '{classId}' contains duplicate merged key '{entry.schemaKey}'.");
                }
                if (!client.TryGetMember(entry.memberId, out Member? member))
                {
                    throw new InvalidOperationException(
                        $"Class constructor schema field '{entry.schemaKey}' references missing member '{entry.memberId}'.");
                }
                member = NeoInterfaceDispatch.Of(client).StoredMember(member);
                // A closed instance's members carry the env their types read
                // params in, as the server's field `memberEnv` (P127 §1.2).
                Member resolvedMember = closed
                    ? NeoGenericResolution.SubstituteOwnedMember(client, member, genericEnv)
                    : NeoGenericResolution.SubstituteMember(client, member, genericEnv);
                membersBySchemaKey[entry.schemaKey] = resolvedMember;
                if (!IsStoredConstructorMember(resolvedMember))
                    continue;
                stored.Add((entry, resolvedMember));
                if (HasExplicitDefaultValue(resolvedMember))
                {
                    defaultedMemberCount++;
                }
            }
            var resolved = new RuntimeClassPlan
            {
                stored = stored,
                schema = schema,
                genericEnv = genericEnv,
                schemaByKey = schemaByKey,
                membersBySchemaKey = membersBySchemaKey,
                factoryMember = UnplacedClassMember(client, classId, classArguments),
                defaultedMemberCount = defaultedMemberCount,
            };
            if (classArguments is null)
            {
                lock (cache.gate)
                {
                    cache.classPlans[classId] = resolved;
                }
            }
            else
            {
                lock (cache.gate)
                    cache.constructedClassPlans[(classId, argumentsKey)] = resolved;
            }
            return resolved;
        }

        /// <summary>
        /// <see cref="ResolveRuntimeClassPlan"/> for a class row in
        /// <paramref name="slot"/>. A plan is cached by its class and
        /// arguments, and only building one reads the environment the slot's
        /// row resolves in, so that environment is resolved on a miss alone.
        /// </summary>
        private static RuntimeClassPlan ResolveSlotClassPlan(
            NeoClient client,
            Member? slot,
            string classId,
            IReadOnlyDictionary<string, NeoGenericEnvEntry>? ownerEnv,
            IReadOnlyDictionary<string, TypeBinding>? stamp,
            IReadOnlyDictionary<string, TypeBinding>? classArguments)
        {
            if (classArguments is null)
                return ResolveRuntimeClassPlan(client, classId);
            ConstructorSchemaCache cache = ConstructorSchemaCaches.GetOrCreateValue(client);
            lock (cache.gate)
            {
                if (classArguments.Count == 0)
                {
                    if (cache.classPlans.TryGetValue(classId, out RuntimeClassPlan? plain))
                        return plain;
                }
                else if (cache.constructedClassPlans.TryGetValue(
                    (classId, new GenericBindingsKey(classArguments)),
                    out RuntimeClassPlan? constructed))
                {
                    return constructed;
                }
            }
            return ResolveRuntimeClassPlan(
                client,
                classId,
                NeoGenericResolution.SlotRowEnv(client, slot, ownerEnv, stamp, classId),
                classArguments);
        }

        /// <param name="ownerPath">
        /// The root-anchored path of the row that owns the slot this default
        /// fills — see <see cref="CreateWritableClassValueRow"/>. The slot's
        /// own path is built only for a default that descends.
        /// </param>
        /// <param name="key">The slot's key in its owner.</param>
        private static MemberValue? CreateDefaultValueRow(
            NeoClient client,
            Member schemaMember,
            List<MemberValue> rows,
            NeoTimestamp nowIso,
            NeoConstructionScope scope,
            IReadOnlyDictionary<string, NeoGenericEnvEntry> env,
            string ownerPath,
            string key)
        {
            // Both callers have already dispatched computed defaults to
            // MaterializeInitializedValue. Only literal payloads reach here.
            switch (schemaMember)
            {
                case NullMember member:
                    return member.defaultValue is null
                        ? null
                        : CreateNullValueRow(nowIso, member.defaultValue.classId);
                case BoolMember member:
                    return member.defaultValue is null
                        ? null
                        : new BoolMemberValue
                        {
                            id = NewRowId(),
                            createdAt = nowIso,
                            updatedAt = nowIso,
                            value = member.defaultValue.value,
                            classId = member.defaultValue.classId,
                        };
                case IntMember member:
                    return member.defaultValue is null
                        ? null
                        : new NumberMemberValue
                        {
                            id = NewRowId(),
                            createdAt = nowIso,
                            updatedAt = nowIso,
                            value = member.defaultValue.value,
                            classId = member.defaultValue.classId,
                        };
                case FloatMember member:
                    return member.defaultValue is null
                        ? null
                        : new NumberMemberValue
                        {
                            id = NewRowId(),
                            createdAt = nowIso,
                            updatedAt = nowIso,
                            value = member.defaultValue.value,
                            classId = member.defaultValue.classId,
                        };
                case Vector2Member member:
                    return CreateDefaultVector2Row(nowIso, member.defaultValue);
                case Vector2IntMember member:
                    return CreateDefaultVector2Row(nowIso, member.defaultValue);
                case Vector3Member member:
                    return CreateDefaultVector3Row(nowIso, member.defaultValue);
                case Vector3IntMember member:
                    return CreateDefaultVector3Row(nowIso, member.defaultValue);
                case ColorMember member:
                    return CreateDefaultColorRow(nowIso, member.defaultValue);
                case DecimalMember member:
                    return CreateDefaultDecimalRow(nowIso, member.defaultValue);
                // P67 §6 — copied, not aliased, like every other
                // reference-typed default row above.
                case VariantMember member:
                    return member.defaultValue is null
                        ? null
                        : new VariantMemberValue
                        {
                            id = NewRowId(),
                            createdAt = nowIso,
                            updatedAt = nowIso,
                            value = member.defaultValue.value is null
                                ? null
                                : new VariantRefValue
                                {
                                    classId = member.defaultValue.value.classId,
                                    variantId = member.defaultValue.value.variantId,
                                    rowValueId = member.defaultValue.value.rowValueId,
                                },
                            classId = member.defaultValue.classId,
                        };
                case DelegateMember member:
                    return member.defaultValue is null ? null : new DelegateMemberValue
                    {
                        id = NewRowId(),
                        createdAt = nowIso,
                        updatedAt = nowIso,
                        value = member.defaultValue.value?.PersistedCopy(),
                    };
                case ActionMember member:
                    return member.defaultValue is null ? null : new ActionMemberValue
                    {
                        id = NewRowId(),
                        createdAt = nowIso,
                        updatedAt = nowIso,
                        value = member.defaultValue.value?.PersistedCopy(),
                    };
                case StringMember member:
                    return member.defaultValue is null
                        ? null
                        : new StringMemberValue
                        {
                            id = NewRowId(),
                            createdAt = nowIso,
                            updatedAt = nowIso,
                            value = member.defaultValue.value,
                            neoLocalizationMode = member.defaultValue is StringMemberValueBase stringDefault
                                ? stringDefault.neoLocalizationMode
                                : null,
                            classId = member.defaultValue.classId,
                        };
                case EnumMember member:
                    return member.defaultValue is null
                        ? null
                        : new ArrayMemberValue
                        {
                            id = NewRowId(),
                            createdAt = nowIso,
                            updatedAt = nowIso,
                            value = CloneArray(member.defaultValue.value),
                            classId = member.defaultValue.classId,
                        };
                case LookupMember member:
                    return member.defaultValue is null
                        ? null
                        : new ArrayMemberValue
                        {
                            id = NewRowId(),
                            createdAt = nowIso,
                            updatedAt = nowIso,
                            value = CloneArray(member.defaultValue.value),
                            classId = member.defaultValue.classId,
                        };
                case DialogueLookupMember member:
                    return member.defaultValue is null
                        ? null
                        : new ArrayMemberValue
                        {
                            id = NewRowId(),
                            createdAt = nowIso,
                            updatedAt = nowIso,
                            value = CloneArray(member.defaultValue.value),
                            classId = member.defaultValue.classId,
                        };
                case SpriteMember member:
                    return member.defaultValue is null
                        ? null
                        : MemberValueFactory.Create(
                            member,
                            member.defaultValue.value,
                            NewRowId(),
                            nowIso,
                            nowIso);
                case AudioMember member:
                    return member.defaultValue is null
                        ? null
                        : MemberValueFactory.Create(
                            member,
                            member.defaultValue.value,
                            NewRowId(),
                            nowIso,
                            nowIso);
                case ClassMember member:
                    return CreateDefaultClassValueRow(
                        client,
                        member,
                        rows,
                        nowIso,
                        scope,
                        env,
                        Path());
                case TupleMember member:
                    if (member.defaultValue is null)
                    {
                        if (member.Requirement == NeoMemberRequirementKind.Required)
                            throw new InvalidOperationException($"Required tuple '{Path()}' needs an initializer or constructor argument.");
                        return null;
                    }
                    return CloneTupleValueRow(client, member,
                        (ArrayMemberValue)MemberValueFactory.Create(member, member.defaultValue.value, NewRowId(), nowIso, nowIso),
                        rows, nowIso, scope, env, Path(), new Dictionary<string, string>());
                case DictionaryMember member:
                    return CreateDefaultDictionaryValueRow(
                        client,
                        member,
                        rows,
                        nowIso,
                        scope,
                        env,
                        Path());
                case ListMember member:
                    return CreateDefaultListValueRow(
                        client,
                        member,
                        rows,
                        nowIso,
                        scope,
                        env,
                        Path());
                case ObjectMember member:
                    return MemberValueFactory.CreateFromDefault(member, NewRowId(), nowIso, nowIso);
                default:
                    return null;
            }

            string Path() => $"{ownerPath}.{key}";
        }

        private static ObjectMemberValue? CreateDefaultClassValueRow(
            NeoClient client,
            ClassMember member,
            List<MemberValue> rows,
            NeoTimestamp nowIso,
            NeoConstructionScope scope,
            IReadOnlyDictionary<string, NeoGenericEnvEntry> env,
            string path)
        {
            if (member.defaultValue is null || member.defaultValue.value is null)
            {
                return null;
            }
            var effectiveClassId = member.RowClassId(member.defaultValue.classId);
            AssertMemberWiseConstructionIsAvailable(client, effectiveClassId);
            // The slot's constructed arguments travel with every descent
            // below — the default's effective type may be the DECLARED open
            // type, closed only by the slot (specs/class-generics.md
            // §4.1) — read in the environment of the slot's owner.
            // A class its interface slot leaves open carries a stamp (#2556).
            Dictionary<string, TypeBinding>? stamp = (member.defaultValue as ObjectMemberValueBase)?.genericBindings;
            IReadOnlyDictionary<string, TypeBinding>? classArguments =
                client.SlotClassArguments(member, effectiveClassId, stamp);
            RuntimeClassPlan classPlan = ResolveSlotClassPlan(
                client,
                member,
                effectiveClassId,
                env,
                stamp,
                classArguments);
            // A constructed slot admits the default's class as the server's
            // default construction does, once its params are known bound.
            if (member.DeclaredInterfaceId is null && member.classArguments is { Count: > 0 })
            {
                NeoSlotAdmission admission = NeoGenericResolution.ConstructedSlotAccepts(client, member, effectiveClassId, env);
                if (!admission.ok)
                {
                    throw new InvalidOperationException(
                        $"Cannot create a value of class \"{ClassName(client, effectiveClassId)}\" in constructed slot \"{member.name}\": {admission.reason}.");
                }
            }
            var clonedIds = new Dictionary<string, string>(StringComparer.Ordinal);
            var provided = CloneDefaultClassChildren(
                client,
                member,
                member.defaultValue.value,
                classPlan,
                rows,
                nowIso,
                scope,
                path,
                clonedIds);
            var row = CreateWritableClassValueRow(
                client,
                effectiveClassId,
                provided,
                rows,
                nowIso,
                scope,
                path,
                classArguments,
                classPlan,
                requireCompleteDefault: true);
            // The row is the binding node the stamp closes, as a cloned row's is.
            if (stamp is not null)
                row.genericBindings ??= new Dictionary<string, TypeBinding>(stamp);
            client.CaptureClonedListenerDefaults(clonedIds, member, row);
            client.CaptureAuthoredListenerDefaults(member.defaultValue!.changeListeners, member.defaultValue.changeListenerEndpoints, clonedIds, member, row);
            return row;
        }

        /// <param name="plan">The class plan the caller resolved for the row these fields fill.</param>
        private static Dictionary<string, string> CloneDefaultClassChildren(
            NeoClient client,
            Member placement,
            Dictionary<string, string>? source,
            RuntimeClassPlan plan,
            List<MemberValue> rows,
            NeoTimestamp nowIso,
            NeoConstructionScope scope,
            string path,
            Dictionary<string, string> clonedIdsBySourceId)
        {
            // The row takes this dictionary and adds its defaulted members.
            var result = new Dictionary<string, string>((source?.Count ?? 0) + plan.defaultedMemberCount);
            if (source is null || source.Count == 0)
                return result;
            var env = plan.genericEnv;

            foreach (var pair in source)
            {
                if (!plan.schemaByKey.ContainsKey(pair.Key))
                    throw new InvalidOperationException($"Class default '{path}' supplies unknown schema key '{pair.Key}'.");
                Member effectiveMember = plan.membersBySchemaKey[pair.Key];
                if (effectiveMember.storageKey is not null)
                    EnsureDefaultPartitionLoaded(client, effectiveMember, placement);
                if (!client.TryGetValue(pair.Value, out MemberValue? sourceRow))
                    throw new InvalidOperationException($"Class default '{path}.{pair.Key}' references missing value '{pair.Value}'.");

                // P43 §1.1a — an init-backed ROW is evaluated, not copied. Its
                // id still names a stored, addressable row in the authored
                // graph; only its interior is computed.
                if (sourceRow.init is not null)
                {
                    string? initValueId = MaterializeInitializedValue(
                        client,
                        effectiveMember,
                        sourceRow,
                        rows,
                        nowIso,
                        scope,
                        env,
                        $"{path}.{pair.Key}");
                    if (initValueId is not null)
                    {
                        result[pair.Key] = initValueId;
                        clonedIdsBySourceId[sourceRow.id] = initValueId;
                    }
                    continue;
                }

                var cloned = CloneStoredValueForMember(
                    client,
                    effectiveMember,
                    sourceRow,
                    rows,
                    nowIso,
                    scope,
                    // The member's own type reads its params where its binding does.
                    effectiveMember.ownerEnvironment ?? env,
                    $"{path}.{pair.Key}",
                    clonedIdsBySourceId);

                rows.Add(cloned);
                result[pair.Key] = cloned.id;
                clonedIdsBySourceId[sourceRow.id] = cloned.id;
            }
            return result;
        }

        /// <summary>
        /// A default has no row of its own, so the class that declares
        /// <paramref name="placement"/> names the partition its fields start.
        /// </summary>
        private static void EnsureDefaultPartitionLoaded(NeoClient client, Member field, Member placement)
        {
            Member declaration = placement;
            while (!declaration.DeclaresWireField("defaultValue")
                && declaration.extendsMemberId is string baseId
                && client.TryGetMember(baseId, out Member? inherited))
                declaration = inherited;
            foreach (string classId in DeclaringClassIds(client, declaration.id))
                client.EnsureMemberPartitionLoaded(field, classId);
        }

        /// <summary>
        /// Clones the effective schema surface of a stored Class row. A P75
        /// construction root may omit every constructor-settled key from its
        /// persisted body, so enumerating <c>source.value</c> loses exactly the
        /// defaults this path is responsible for reproducing.
        /// </summary>
        /// <param name="plan">The class plan the caller resolved for the clone these fields fill.</param>
        private static Dictionary<string, string> CloneResolvedClassChildren(
            NeoClient client,
            ObjectMemberValue source,
            RuntimeClassPlan plan,
            List<MemberValue> rows,
            NeoTimestamp nowIso,
            NeoConstructionScope scope,
            string path,
            Dictionary<string, string> clonedIdsBySourceId, bool partial = false)
        {
            // The clone takes this dictionary and adds its defaulted members.
            var result = new Dictionary<string, string>((source.value?.Count ?? 0) + plan.defaultedMemberCount);
            IReadOnlyDictionary<string, NeoGenericEnvEntry> env = plan.genericEnv;
            // Nothing runs between two keys the source omits, so a source
            // that could not answer one is not asked again for the next.
            bool sourceIsBare = false;
            foreach (MergedSchemaEntry entry in plan.schema)
            {
                if (partial && source.value?.ContainsKey(entry.schemaKey) != true)
                    continue;
                MemberValue? sourceRow = client.ResolveClonedClassChildRow(
                    source,
                    entry.schemaKey,
                    ref sourceIsBare);
                if (sourceRow is null && source.value?.TryGetValue(entry.schemaKey, out var sourceValueId) == true)
                    throw new InvalidOperationException($"Class default '{path}.{entry.schemaKey}' references missing value '{sourceValueId}'.");
                if (sourceRow is null || sourceRow.IsRemoved)
                    continue;
                Member effectiveMember = plan.membersBySchemaKey[entry.schemaKey];
                if (sourceRow.init is not null)
                {
                    string? initValueId = MaterializeInitializedValue(
                        client,
                        effectiveMember,
                        sourceRow,
                        rows,
                        nowIso,
                        scope,
                        env,
                        $"{path}.{entry.schemaKey}");
                    if (initValueId is not null)
                    {
                        result[entry.schemaKey] = initValueId;
                        clonedIdsBySourceId[sourceRow.id] = initValueId;
                    }
                    continue;
                }

                MemberValue cloned = CloneStoredValueForMember(
                    client,
                    effectiveMember,
                    sourceRow,
                    rows,
                    nowIso,
                    scope,
                    // The member's own type reads its params where its binding does.
                    effectiveMember.ownerEnvironment ?? env,
                    $"{path}.{entry.schemaKey}",
                    clonedIdsBySourceId, partial);
                rows.Add(cloned);
                result[entry.schemaKey] = cloned.id;
                clonedIdsBySourceId[sourceRow.id] = cloned.id;
            }
            return result;
        }

        private static ObjectMemberValue? CreateDefaultDictionaryValueRow(
            NeoClient client,
            DictionaryMember member,
            List<MemberValue> rows,
            NeoTimestamp nowIso,
            NeoConstructionScope scope,
            IReadOnlyDictionary<string, NeoGenericEnvEntry> env,
            string path)
        {
            if (member.defaultValue is null)
                return null;
            var source = new ObjectMemberValue
            {
                id = "__neo_embedded_dictionary_default",
                value = member.defaultValue.value,
                comparer = member.defaultValue.comparer,
                classId = member.defaultValue.classId,
            };
            var clonedIds = new Dictionary<string, string>(StringComparer.Ordinal);
            var row = CloneDictionaryValueRow(
                client,
                member,
                source,
                rows,
                nowIso,
                scope,
                env,
                path,
                clonedIds);
            client.CaptureClonedListenerDefaults(clonedIds, member, row);
            client.CaptureAuthoredListenerDefaults(
                member.defaultValue.changeListeners, member.defaultValue.changeListenerEndpoints,
                clonedIds, member, row);
            return row;
        }

        private static ArrayMemberValue? CreateDefaultListValueRow(
            NeoClient client,
            ListMember member,
            List<MemberValue> rows,
            NeoTimestamp nowIso,
            NeoConstructionScope scope,
            IReadOnlyDictionary<string, NeoGenericEnvEntry> env,
            string path)
        {
            if (member.defaultValue is null)
                return null;
            var source = new ArrayMemberValue
            {
                id = "__neo_embedded_list_default",
                value = member.defaultValue.value,
                classId = member.defaultValue.classId,
            };
            var clonedIds = new Dictionary<string, string>(StringComparer.Ordinal);
            var row = CloneListValueRow(
                client,
                member,
                source,
                rows,
                nowIso,
                scope,
                env,
                path,
                clonedIds);
            client.CaptureClonedListenerDefaults(clonedIds, member, row);
            client.CaptureAuthoredListenerDefaults(
                member.defaultValue.changeListeners, member.defaultValue.changeListenerEndpoints,
                clonedIds, member, row);
            return row;
        }

        private static MemberValue CloneStoredValueForMember(
            NeoClient client,
            Member member,
            MemberValue source,
            List<MemberValue> rows,
            NeoTimestamp nowIso,
            NeoConstructionScope scope,
            IReadOnlyDictionary<string, NeoGenericEnvEntry> env,
            string path,
            Dictionary<string, string> clonedIdsBySourceId, bool partial = false)
        {
            MemberValue clone = CloneStoredValueForMemberCore(
                client, member, source, rows, nowIso, scope, env, path, clonedIdsBySourceId, partial);
            clone.sourceValueId = client.CopiedSourceId(source);
            clonedIdsBySourceId[source.id] = clone.id;
            client.CaptureAuthoredListenerDefaults(
                source.changeListeners, source.changeListenerEndpoints,
                clonedIdsBySourceId, member, clone, source.id);
            return clone;
        }

        private static MemberValue CloneStoredValueForMemberCore(
            NeoClient client,
            Member member,
            MemberValue source,
            List<MemberValue> rows,
            NeoTimestamp nowIso,
            NeoConstructionScope scope,
            IReadOnlyDictionary<string, NeoGenericEnvEntry> env,
            string path,
            Dictionary<string, string> clonedIdsBySourceId, bool partial = false)
        {
            // Exported nulls have no payload shape from which the JSON reader can
            // infer a carrier. Resolve it from the member before cloning.
            if (source is NullMemberValue && member is
                BoolMember or IntMember or FloatMember or StringMember or DecimalMember
                or Vector2Member or Vector2IntMember or Vector3Member or Vector3IntMember
                or ColorMember or EnumMember or LookupMember or DialogueLookupMember
                or SpriteMember or AudioMember or DelegateMember or VariantMember
                or ClassMember or ListMember or DictionaryMember)
            {
                if (member.Requirement == NeoMemberRequirementKind.Required)
                    throw new InvalidOperationException($"Class default '{path}' has a null required value.");
                var typedSource = MemberValueFactory.Create(
                    member, new NeoValuePayload(null, source.classId),
                    source.id, source.createdAt, source.updatedAt);
                typedSource.genericBindings = source.genericBindings;
                source = typedSource;
            }

            if (partial && source is PartialLeafMemberValue leaf)
                return new PartialLeafMemberValue { id = NewRowId(), createdAt = nowIso, updatedAt = nowIso, value = leaf.value?.Clone() };

            switch (member)
            {
                case NullMember:
                    return CreateNullValueRow(nowIso, source.classId);
                case BoolMember when source is BoolMemberValue sourceValue:
                    return new BoolMemberValue
                    {
                        id = NewRowId(),
                        createdAt = nowIso,
                        updatedAt = nowIso,
                        value = sourceValue.value,
                        classId = source.classId,
                    };
                case IntMember or FloatMember
                    when source is NumberMemberValue sourceValue:
                    return new NumberMemberValue
                    {
                        id = NewRowId(),
                        createdAt = nowIso,
                        updatedAt = nowIso,
                        value = sourceValue.value,
                        classId = source.classId,
                    };
                case Vector2Member or Vector2IntMember
                    when source is Vector2MemberValue sourceValue:
                    return new Vector2MemberValue
                    {
                        id = NewRowId(),
                        createdAt = nowIso,
                        updatedAt = nowIso,
                        value = CloneVector2(sourceValue.value),
                        classId = source.classId,
                    };
                case Vector3Member or Vector3IntMember
                    when source is Vector3MemberValue sourceValue:
                    return new Vector3MemberValue
                    {
                        id = NewRowId(),
                        createdAt = nowIso,
                        updatedAt = nowIso,
                        value = CloneVector3(sourceValue.value),
                        classId = source.classId,
                    };
                case ColorMember when source is ColorMemberValue sourceValue:
                    return new ColorMemberValue
                    {
                        id = NewRowId(),
                        createdAt = nowIso,
                        updatedAt = nowIso,
                        value = CloneColor(sourceValue.value),
                        classId = source.classId,
                    };
                case DecimalMember when source is StringMemberValue sourceValue:
                    return new StringMemberValue
                    {
                        id = NewRowId(),
                        createdAt = nowIso,
                        updatedAt = nowIso,
                        value = sourceValue.value,
                        classId = source.classId,
                    };
                case StringMember when source is StringMemberValue sourceValue:
                    return new StringMemberValue
                    {
                        id = NewRowId(),
                        createdAt = nowIso,
                        updatedAt = nowIso,
                        value = sourceValue.value,
                        neoLocalizationMode = sourceValue.neoLocalizationMode,
                        classId = source.classId,
                    };
                case EnumMember or LookupMember or DialogueLookupMember
                    when source is ArrayMemberValue sourceValue:
                    return new ArrayMemberValue
                    {
                        id = NewRowId(),
                        createdAt = nowIso,
                        updatedAt = nowIso,
                        value = CloneArray(sourceValue.value),
                        classId = source.classId,
                    };
                case SpriteMember when source is SpriteMemberValue sourceValue:
                    return new SpriteMemberValue
                    {
                        id = NewRowId(),
                        createdAt = nowIso,
                        updatedAt = nowIso,
                        value = sourceValue.value is null
                            ? null
                            : sourceValue.value.Copy(),
                        classId = source.classId,
                    };
                case AudioMember when source is FileMemberValue sourceValue:
                    return new FileMemberValue
                    {
                        id = NewRowId(),
                        createdAt = nowIso,
                        updatedAt = nowIso,
                        value = sourceValue.value is null
                            ? null
                            : new FileValue { fileId = sourceValue.value.fileId },
                        classId = source.classId,
                    };
                case DelegateMember when source is DelegateMemberValue sourceValue:
                    return new DelegateMemberValue
                    {
                        id = NewRowId(),
                        createdAt = nowIso,
                        updatedAt = nowIso,
                        value = sourceValue.value?.PersistedCopy(),
                        classId = source.classId,
                    };
                case ActionMember when source is ActionMemberValue sourceValue:
                    return new ActionMemberValue
                    {
                        id = NewRowId(),
                        createdAt = nowIso,
                        updatedAt = nowIso,
                        value = sourceValue.value?.PersistedCopy(),
                        classId = source.classId,
                    };
                case VariantMember when source is VariantMemberValue sourceValue:
                    return new VariantMemberValue
                    {
                        id = NewRowId(),
                        createdAt = nowIso,
                        updatedAt = nowIso,
                        classId = source.classId,
                        value = sourceValue.value is null ? null : new VariantRefValue
                        {
                            classId = sourceValue.value.classId,
                            variantId = sourceValue.value.variantId,
                            rowValueId = sourceValue.value.rowValueId,
                        },
                    };
                case ClassMember classMember
                    when source is ObjectMemberValue sourceValue:
                    {
                        if (sourceValue.value is null)
                        {
                            if (classMember.Requirement == NeoMemberRequirementKind.Required)
                                throw new InvalidOperationException($"Class default '{path}' has a null required value.");
                            return new ObjectMemberValue
                            {
                                id = NewRowId(),
                                createdAt = nowIso,
                                updatedAt = nowIso,
                                classId = sourceValue.classId,
                                value = null,
                            };
                        }
                        string classId = classMember.RowClassId(sourceValue.classId);
                        if (sourceValue.instanceConstructorId is string constructorId)
                        {
                            ConstructorRecord constructor = RequireConstructorRecord(client, classId,
                                classId, constructorId);
                            for (int index = 0; index < constructor.argumentTypes.Length; index++)
                            {
                                string parameterId = NeoClient.ConstructorParameterId(constructor, index);
                                if (!NeoParameterDefaults.HasDefault(constructor.argumentTypes[index])
                                    && sourceValue.constructorArgs?.ContainsKey(parameterId) != true)
                                {
                                    throw new InvalidOperationException(
                                        $"Class default '{path}' constructor '{constructorId}' is missing argument '{parameterId}'.");
                                }
                            }
                        }
                        var classArguments = client.SlotClassArguments(classMember, classId, sourceValue.genericBindings);
                        // The clone's environment reads the slot's arguments
                        // in the owner's (env), as the server clone does.
                        RuntimeClassPlan classPlan = ResolveSlotClassPlan(
                            client,
                            classMember,
                            classId,
                            env,
                            sourceValue.genericBindings,
                            classArguments);
                        // Frame overrides describe only the authored paths. Filling
                        // a Partial<T> with T's defaults would construct the clip
                        // again when T is also the owner of that animation.
                        ObjectMemberValue clone;
                        if (partial || classMember.Payload == NeoMemberPayloadKind.Partial)
                        {
                            clone = new ObjectMemberValue
                            {
                                id = NewRowId(),
                                classId = classId,
                                createdAt = nowIso,
                                updatedAt = nowIso,
                                value = CloneResolvedClassChildren(client, sourceValue, classPlan, rows, nowIso, scope, path, clonedIdsBySourceId, partial: true),
                            };
                        }
                        else
                        {
                            clone = CreateWritableClassValueRow(
                                client,
                                classId,
                                CloneResolvedClassChildren(
                                    client,
                                    sourceValue,
                                    classPlan,
                                    rows,
                                    nowIso,
                                    scope,
                                    path,
                                    clonedIdsBySourceId),
                                rows,
                                nowIso,
                                scope,
                                path,
                                classArguments,
                                classPlan,
                                requireCompleteDefault: true);
                        }
                        CopyDefaultConstructionProvenance(
                            client,
                            sourceValue,
                            clone,
                            clonedIdsBySourceId,
                            classPlan.genericEnv);
                        return clone;
                    }
                case TupleMember tupleMember when source is ArrayMemberValue sourceValue:
                    return CloneTupleValueRow(client, tupleMember, sourceValue, rows, nowIso, scope, env, path, clonedIdsBySourceId);
                // P127 §1.3. A Type, CultureInfo or NumberFormatInfo payload,
                // in its own slot or a box.
                case ObjectMember { objectType: NeoObjectTypeKind.Type or NeoObjectTypeKind.CultureInfo or NeoObjectTypeKind.NumberFormatInfo }
                    when source is PayloadMemberValue sourceValue:
                    return new PayloadMemberValue
                    {
                        id = NewRowId(),
                        createdAt = nowIso,
                        updatedAt = nowIso,
                        value = (JObject?)sourceValue.value?.DeepClone(),
                    };
                case ObjectMember when source.valueType is TypeBinding valueType:
                    return CloneBoxRow(client, valueType, source, rows, nowIso, scope, env, path, clonedIdsBySourceId);
                case ObjectMember when source is NullMemberValue:
                    return CreateNullValueRow(nowIso, null);
                // An object slot's class value is owned, as a class field's is (§1.2).
                case ObjectMember when source.classId is string heldClassId:
                    return CloneStoredValueForMemberCore(
                        client,
                        NeoTypeBindingViews.View(TypeBinding.Closed(new TypeHead(MemberKind.Class, true, classId: heldClassId))),
                        source,
                        rows,
                        nowIso,
                        scope,
                        env,
                        path,
                        clonedIdsBySourceId);
                case DictionaryMember dictionaryMember
                    when source is ObjectMemberValue sourceValue:
                    return CloneDictionaryValueRow(
                        client,
                        dictionaryMember,
                        sourceValue,
                        rows,
                        nowIso,
                        scope,
                        env,
                        path,
                        clonedIdsBySourceId);
                case ListMember listMember
                    when source is ArrayMemberValue sourceValue:
                    return CloneListValueRow(
                        client,
                        listMember,
                        sourceValue,
                        rows,
                        nowIso,
                        scope,
                        env,
                        path,
                        clonedIdsBySourceId);
                default:
                    throw new InvalidOperationException(
                        $"Class default '{path}' references value '{source.id}' with carrier '{NeoDiagnostic.NameOf(source)}', which cannot supply member '{member.id}' of kind '{member.kind}'.");
            }
        }

        /// <summary>
        /// A box (P127 §1.3): its payload cloned as a field of its held type,
        /// beside the same held type. <c>new object()</c> and a built-in
        /// comparer hold no rows.
        /// </summary>
        private static MemberValue CloneBoxRow(
            NeoClient client,
            TypeBinding valueType,
            MemberValue source,
            List<MemberValue> rows,
            NeoTimestamp nowIso,
            NeoConstructionScope scope,
            IReadOnlyDictionary<string, NeoGenericEnvEntry> env,
            string path,
            Dictionary<string, string> clonedIdsBySourceId)
        {
            NeoBoxForm form = client.TypeRules.Box(valueType);
            MemberValue clone = form.Kind switch
            {
                NeoBoxFormKind.Member => CloneStoredValueForMemberCore(
                    client, form.Member!, source, rows, nowIso, scope, env, path, clonedIdsBySourceId),
                NeoBoxFormKind.Identity => new ObjectMemberValue
                {
                    id = NewRowId(),
                    createdAt = nowIso,
                    updatedAt = nowIso,
                    value = new Dictionary<string, string>(),
                },
                NeoBoxFormKind.Comparer => new PayloadMemberValue
                {
                    id = NewRowId(),
                    createdAt = nowIso,
                    updatedAt = nowIso,
                    value = (JObject?)((PayloadMemberValue)source).value?.DeepClone(),
                },
                _ => throw new InvalidOperationException($"Class default '{path}' holds value '{source.id}': {form.Invalid}"),
            };
            clone.valueType = valueType;
            return clone;
        }

        private static void CopyDefaultConstructionProvenance(
            NeoClient client,
            ObjectMemberValue source,
            ObjectMemberValue clone,
            IReadOnlyDictionary<string, string> clonedIdsBySourceId,
            IReadOnlyDictionary<string, NeoGenericEnvEntry> env)
        {
            clone.genericBindings = source.genericBindings is null
                ? null
                : new Dictionary<string, TypeBinding>(source.genericBindings);
            clone.instanceVariantId = source.instanceVariantId;
            clone.instanceVariantRowValueId = source.instanceVariantRowValueId;
            if (source.hasInstanceAppliedVariant)
            {
                clone.instanceAppliedVariantId = source.instanceAppliedVariantId;
                clone.instanceAppliedVariantRowValueId = source.instanceAppliedVariantRowValueId;
            }

            Dictionary<string, JToken?>? constructorArgs = null;
            if (source.constructorArgs is not null)
            {
                constructorArgs = new Dictionary<string, JToken?>(
                    StringComparer.Ordinal);
                foreach (KeyValuePair<string, JToken?> argument in source.constructorArgs)
                {
                    constructorArgs[argument.Key] = argument.Value?.DeepClone();
                }
            }
            if (source.instanceConstructorId is string constructorId
                && constructorArgs is not null
                && client.TryGetConstructor(
                    constructorId,
                    out ConstructorRecord? constructor))
            {
                for (int index = 0; index < constructor.argumentTypes.Length; index++)
                {
                    FunctionArgumentTypeInfo parameter = constructor.argumentTypes[index];
                    TypeInfo closed = NeoNSFunctionRuntime.ContainsGeneric(parameter)
                        ? NeoGenericResolution.SubstituteTypeInfo(client, parameter, env)
                        : parameter;
                    if (closed.type != MemberKind.Generic && !NeoTypeSources.ConstructorArgumentStoresRow(closed))
                    {
                        continue;
                    }
                    string parameterId = NeoClient.ConstructorParameterId(
                        constructor,
                        index);
                    if (constructorArgs.TryGetValue(parameterId, out JToken? selectionToken)
                        && selectionToken is JObject selection
                        && parameter.classId is string variantClassId
                        && NeoReferenceTypes.IsVariantClass(client, variantClassId)
                        && NeoClient.ConstructorArgumentRowId(selection) is string boundRowId
                        && clonedIdsBySourceId.TryGetValue(boundRowId, out var copiedRowId))
                        selection["rowValueId"] = copiedRowId;
                    if (!constructorArgs.TryGetValue(parameterId, out JToken? token)
                        || token?.Type != JTokenType.String
                        || token.Value<string>() is not string sourceValueId
                        || !clonedIdsBySourceId.TryGetValue(
                            sourceValueId,
                            out var clonedValueId))
                    {
                        continue;
                    }
                    constructorArgs[parameterId] = new JValue(clonedValueId);
                }
            }
            if (!source.hasInstanceConstructorId)
            {
                clone.constructorArgs = constructorArgs;
                return;
            }
            if (constructorArgs is null)
            {
                clone.instanceConstructorId = source.instanceConstructorId;
                clone.constructorArgs = null;
                return;
            }
            NeoClient.StampConstructionProvenance(
                clone,
                source.instanceConstructorId,
                constructorArgs);
        }

        private static ObjectMemberValue CloneDictionaryValueRow(
            NeoClient client,
            DictionaryMember member,
            ObjectMemberValue source,
            List<MemberValue> rows,
            NeoTimestamp nowIso,
            NeoConstructionScope scope,
            IReadOnlyDictionary<string, NeoGenericEnvEntry> env,
            string path,
            Dictionary<string, string> clonedIdsBySourceId)
        {
            // Entries substitute their member through the source row's
            // placed type, or the creation env for a template default. The
            // clone's own typeSource is placed when the construction publishes.
            var entryEnv = NeoGenericResolution.RowEnvOr(client, source, member, env);
            Dictionary<string, string>? value = null;
            if (source.value is not null)
            {
                value = new Dictionary<string, string>(source.value.Count, StringComparer.Ordinal);
                if (!client.TryGetMember(
                        member.entryMemberId,
                        out Member? entryMember))
                {
                    throw new InvalidOperationException(
                        $"Dictionary default for '{member.name}' references missing entry member '{member.entryMemberId}'.");
                }
                entryMember = NeoGenericResolution.SubstituteMember(client, entryMember, entryEnv);
                Member? keyMember = DictionaryKeyMember(client, member, entryEnv);
                foreach (var pair in source.value)
                {
                    string key = keyMember is null ? pair.Key : CloneChild(keyMember, pair.Key, $"{path}.Keys[{value.Count}]");
                    value.Add(key, CloneChild(entryMember, pair.Value, $"{path}[{key}]"));
                }
            }

            NeoCollectionComparer? comparer = NeoClient.CopyCollectionComparer(source.comparer);
            if (comparer is { kind: NeoCollectionComparerKind.Value, valueId: string comparerId })
            {
                if (!client.TryGetValue(comparerId, out ObjectMemberValue? comparerRow) || comparerRow.classId is not string classId)
                    throw new InvalidOperationException($"Dictionary default for '{member.name}' references missing comparer '{comparerId}'.");
                comparer.valueId = CloneChild(UnplacedClassMember(client, classId, null, comparerRow), comparerId, $"{path}.Comparer");
            }
            return new ObjectMemberValue
            {
                id = NewRowId(),
                createdAt = nowIso,
                updatedAt = nowIso,
                value = value,
                classId = source.classId,
                comparer = comparer,
            };

            string CloneChild(Member child, string id, string childPath)
            {
                if (!client.TryGetValue(id, out MemberValue? sourceRow))
                    throw new InvalidOperationException($"Dictionary default for '{member.name}' at '{childPath}' references missing value '{id}'.");
                // P43 §1.1a. Computed rows evaluate while their literal siblings clone.
                if (sourceRow.init is not null)
                    return MaterializeInitializedValue(client, child, sourceRow, rows, nowIso, scope, entryEnv, childPath)
                        ?? throw new InvalidOperationException($"Dictionary default at '{childPath}' has an initializer that produced no value.");
                MemberValue cloned = CloneStoredValueForMember(client, child, sourceRow, rows, nowIso, scope, entryEnv, childPath, clonedIdsBySourceId);
                rows.Add(cloned);
                return cloned.id;
            }
        }

        private static ArrayMemberValue CloneTupleValueRow(
            NeoClient client, TupleMember member, ArrayMemberValue source, List<MemberValue> rows,
            NeoTimestamp nowIso, NeoConstructionScope scope, IReadOnlyDictionary<string, NeoGenericEnvEntry> env,
            string path, Dictionary<string, string> clonedIdsBySourceId)
        {
            var elementEnv = NeoGenericResolution.RowEnvOr(client, source, member, env);
            string[]? ids = source.value is null ? null : new string[member.elementMemberIds.Length];
            if (source.value is not null)
            {
                if (source.value.Length != member.elementMemberIds.Length)
                    throw new InvalidOperationException($"Tuple default '{path}' has the wrong arity.");
                for (int index = 0; index < ids!.Length; index++)
                {
                    if (!client.TryGetMember(member.elementMemberIds[index], out Member? element))
                        throw new InvalidOperationException($"Tuple default '{path}' is missing element {index + 1}.");
                    element = NeoGenericResolution.SubstituteMember(client, element, elementEnv);
                    if (!client.TryGetValue(source.value[index], out MemberValue? original))
                        throw new InvalidOperationException($"Tuple default '{path}' is missing value '{source.value[index]}'.");
                    string elementPath = $"{path}.Item{index + 1}";
                    if (original.init is not null)
                    {
                        ids[index] = MaterializeInitializedValue(client, element, original, rows, nowIso, scope, elementEnv, elementPath)
                            ?? throw new InvalidOperationException($"Tuple default '{elementPath}' produced no value.");
                        continue;
                    }
                    MemberValue clone = CloneStoredValueForMember(client, element, original, rows, nowIso, scope, elementEnv, elementPath, clonedIdsBySourceId);
                    rows.Add(clone);
                    ids[index] = clone.id;
                    clonedIdsBySourceId[original.id] = clone.id;
                }
            }
            var row = new ArrayMemberValue
            {
                id = NewRowId(),
                createdAt = nowIso,
                updatedAt = nowIso,
                value = ids,
            };
            return row;
        }

        private static ArrayMemberValue CloneListValueRow(
            NeoClient client,
            ListMember member,
            ArrayMemberValue source,
            List<MemberValue> rows,
            NeoTimestamp nowIso,
            NeoConstructionScope scope,
            IReadOnlyDictionary<string, NeoGenericEnvEntry> env,
            string path,
            Dictionary<string, string> clonedIdsBySourceId)
        {
            // Same entry environment as CloneDictionaryValueRow.
            var entryEnv = NeoGenericResolution.RowEnvOr(client, source, member, env);
            var value = new List<string>();
            if (source.value is not null)
            {
                if (!client.TryGetMember(
                        member.entryMemberId,
                        out Member? entryMember))
                {
                    throw new InvalidOperationException(
                        $"List default for '{member.name}' references missing entry member '{member.entryMemberId}'.");
                }
                entryMember = NeoGenericResolution.SubstituteMember(client, entryMember, entryEnv);
                IEnumerable<string> sourceIds = source.value;
                if (member.ListKind == NeoListKind.Unordered
                    && client.ResolveValueRow(source.id) is not null)
                {
                    sourceIds = client.GetUnorderedListEntryIds(source.id);
                }
                foreach (string sourceId in sourceIds)
                {
                    if (!client.TryGetValue(sourceId, out MemberValue? sourceRow))
                    {
                        throw new InvalidOperationException(
                            $"List default for '{member.name}' references missing value '{sourceId}'.");
                    }
                    // P43 §1.1a — the canonical row-level initializer case: a
                    // literal list whose entries are constructor calls. The
                    // list stays stored and addressable; each computed entry
                    // evaluates its own interior.
                    if (sourceRow.init is not null)
                    {
                        string? initEntryId = MaterializeInitializedValue(
                            client,
                            entryMember,
                            sourceRow,
                            rows,
                            nowIso,
                            scope,
                            entryEnv,
                            $"{path}[{value.Count}]");
                        if (initEntryId is null)
                        {
                            throw new InvalidOperationException(
                                $"List default for '{member.name}' has an entry initializer that produced no value.");
                        }
                        value.Add(initEntryId);
                        continue;
                    }
                    var cloned = CloneStoredValueForMember(
                        client,
                        entryMember,
                        sourceRow,
                        rows,
                        nowIso,
                        scope,
                        entryEnv,
                        $"{path}[{value.Count}]",
                        clonedIdsBySourceId);
                    rows.Add(cloned);
                    value.Add(cloned.id);
                    clonedIdsBySourceId[sourceRow.id] = cloned.id;
                }
            }

            // Unordered entries stay inline here, as on every runtime
            // materialization path. A constructed entry is not staged: its
            // ownership import is deferred, so PrepareConstructedGraph stamps
            // the list as every entry's container (staged or imported) and
            // then clears the payload. A null list (`List<T>? L = null`)
            // clones as null, as the web's default clone keeps it.
            var row = new ArrayMemberValue
            {
                id = NewRowId(),
                createdAt = nowIso,
                updatedAt = nowIso,
                value = source.value is null ? null : value.ToArray(),
                classId = source.classId,
            };
            return row;
        }

        private static NullMemberValue CreateNullValueRow(
            NeoTimestamp nowIso,
            string? classId)
        {
            return new NullMemberValue
            {
                id = NewRowId(),
                createdAt = nowIso,
                updatedAt = nowIso,
                classId = classId,
            };
        }

        private static Vector2MemberValue? CreateDefaultVector2Row(
            NeoTimestamp nowIso,
            MemberValueBase<NeoVector2Value?>? defaultValue)
        {
            return defaultValue is null
                ? null
                : new Vector2MemberValue
                {
                    id = NewRowId(),
                    createdAt = nowIso,
                    updatedAt = nowIso,
                    value = CloneVector2(defaultValue.value),
                    classId = defaultValue.classId,
                };
        }

        private static Vector3MemberValue? CreateDefaultVector3Row(
            NeoTimestamp nowIso,
            MemberValueBase<NeoVector3Value?>? defaultValue)
        {
            return defaultValue is null
                ? null
                : new Vector3MemberValue
                {
                    id = NewRowId(),
                    createdAt = nowIso,
                    updatedAt = nowIso,
                    value = CloneVector3(defaultValue.value),
                    classId = defaultValue.classId,
                };
        }

        /// <summary>
        /// Materializes an authored Color default.
        /// </summary>
        private static ColorMemberValue? CreateDefaultColorRow(
            NeoTimestamp nowIso,
            MemberValueBase<NeoColorValue?>? defaultValue)
        {
            if (defaultValue is null)
                return null;
            return new ColorMemberValue
            {
                id = NewRowId(),
                createdAt = nowIso,
                updatedAt = nowIso,
                value = CloneColor(defaultValue.value),
                classId = defaultValue?.classId,
            };
        }

        private static string[]? CloneArray(string[]? source)
        {
            if (source is null)
                return null;
            var clone = new string[source.Length];
            Array.Copy(source, clone, source.Length);
            return clone;
        }

        private static NeoVector2Value? CloneVector2(NeoVector2Value? source)
        {
            return source is null ? null : new NeoVector2Value { x = source.x, y = source.y };
        }

        private static NeoVector3Value? CloneVector3(NeoVector3Value? source)
        {
            return source is null
                ? null
                : new NeoVector3Value { x = source.x, y = source.y, z = source.z };
        }

        private static NeoColorValue? CloneColor(NeoColorValue? source)
        {
            return source is null
                ? null
                : new NeoColorValue { r = source.r, g = source.g, b = source.b, a = source.a };
        }

        /// <summary>
        /// Materializes an authored Decimal default.
        /// </summary>
        private static StringMemberValue? CreateDefaultDecimalRow(
            NeoTimestamp nowIso,
            MemberValueBase<string?>? defaultValue)
        {
            if (defaultValue is null)
                return null;
            return new StringMemberValue
            {
                id = NewRowId(),
                createdAt = nowIso,
                updatedAt = nowIso,
                value = defaultValue.value,
            };
        }

        public static NeoValuePayload? ValuePayload(
            INeoValuePayloadProvider? value)
        {
            return value?.ToNeoValuePayload();
        }

        public static NeoValuePayload ValuePayload(
            NeoMemberClass node,
            string fallbackClassId)
        {
            return new NeoValuePayload(
                node.value?.value,
                node.value?.classId ?? fallbackClassId);
        }

        public static int? ReadInt(NeoMemberInt member)
        {
            var value = member.value?.value;
            return value.HasValue ? (int)value.Value : null;
        }

        /// <summary>P112 §8. The reference a Lookup member stores; null when it names nothing.</summary>
        public static NeoReference<T>? ReadReference<T>(NeoClient client, NeoMemberLookup node)
        {
            string? selected = ReadSingleSelected(node);
            return selected is null ? null : ReferenceEntry<T>(client, node, selected);
        }

        /// <summary>P112 §8. The reference to <paramref name="id"/> that Lookup <paramref name="node"/> selects.</summary>
        public static NeoReference<T> ReferenceEntry<T>(NeoClient client, NeoMemberLookup node, string id)
        {
            string? holderRowId = node.value?.id;
            if (node.lastReference is NeoReference<T> last
                && ReferenceEquals(last.client, client)
                && ReferenceEquals(last.Holder, node.member)
                && last.TargetId == id
                && last.HolderRowId == holderRowId)
            {
                return last;
            }
            var created = new NeoReference<T>(client, id, node.member, holderRowId);
            node.lastReference = created;
            return created;
        }

        /// <summary>P112 §8. The reference an evaluator value holds: a pending temporary's slot or a function's result.</summary>
        public static NeoReference<T>? ReadReference<T>(NeoClient client, object? value)
        {
            if (value is NeoScript.NSSlotReference)
                return ReadReferenceValue<NeoReference<T>>(client, value);
            return ReadSelectedId(value) is { } selected ? new NeoReference<T>(client, selected, null, null) : null;
        }

        /// <summary>
        /// P112 §4.1 to §4.3. The ids a Lookup member stores for
        /// <paramref name="value"/>, checked as NeoScript checks a rebind.
        /// </summary>
        public static string[]? ReferenceSelection(NeoClient client, NeoMemberLookup node, object? value) =>
            NeoScriptExecutor.ReferenceSelection(client, node.member, node.value?.id, node.ownership, value);

        /// <summary>
        /// P112 §4.1 to §4.3. A new entry of <paramref name="collection"/>,
        /// whose entries are references, for <paramref name="value"/>.
        /// </summary>
        public static NeoValueWritePayload? ReferenceEntryValue(NeoClient client, NeoMember collection, object? value)
        {
            Member entry = collection switch
            {
                NeoMemberList list => list.EntryMember,
                NeoMemberDictionary dictionary => dictionary.EntryMember,
                _ => throw new InvalidOperationException($"{NeoDiagnostic.NameOf(collection)} '{collection.member.name}' has no entries."),
            };
            if (entry is not LookupMember lookup)
                throw new InvalidOperationException($"Collection '{collection.member.name}' holds no references.");
            return Value(NeoScriptExecutor.ReferenceSelection(client, lookup, null, collection.ownership, value));
        }

        public static string? ReadSingleSelected(NeoMemberEnum member)
        {
            var selected = member.Selected();
            return selected.Length > 0 ? selected[0] : null;
        }

        public static string? ReadSingleSelected(NeoMemberLookup member)
        {
            var selected = member.Selected();
            return selected.Length > 0 ? selected[0] : null;
        }

        public static string? ReadSingleSelected(NeoMemberDialogueLookup member)
        {
            var selected = member.Selected();
            return selected.Length > 0 ? selected[0] : null;
        }

        public static TEnum? ReadEnumSingle<TEnum>(
            string[] optionIds,
            Func<string, TEnum> create)
            where TEnum : struct
        {
            return optionIds.Length == 0 ? null : create(optionIds[0]);
        }

        /// <summary>
        /// An evaluator enum, lookup or dialogue value's first id, read in
        /// place: the value <see cref="ToStringArray"/> would copy its first
        /// entry from.
        /// </summary>
        public static string? ReadSelectedId(object? value)
        {
            switch (value)
            {
                case string optionId:
                    return optionId;
                case string[] strings:
                    return strings.Length > 0 ? strings[0] : null;
                case object?[] objects:
                    foreach (object? entry in objects)
                    {
                        if (entry is string optionId)
                            return optionId;
                    }
                    return null;
                default:
                    return null;
            }
        }

        public static TEnum? ReadEnumSingle<TEnum>(
            object? value,
            Func<string, TEnum> create)
            where TEnum : struct
        {
            string? optionId = ReadSelectedId(value);
            return optionId is null ? null : create(optionId);
        }

        // Computed collections carry evaluator values, not generated wrappers. Apply
        // the same per-entry codec as scalar getters, including ownership and nulls.
        public static IReadOnlyList<T> ReadScriptList<T>(object? value, Func<object?, T> read)
        {
            if (value is not IReadOnlyList<object?> entries)
                throw new InvalidOperationException("NeoScript returned an invalid List value.");
            if (entries.Count == 0)
                return Array.Empty<T>();
            var result = new T[entries.Count];
            for (int i = 0; i < entries.Count; i++)
                result[i] = read(entries[i]);
            return result;
        }

        public static IReadOnlyDictionary<string, T> ReadScriptDictionary<T>(object? value, Func<object?, T> read)
        {
            if (value is not IReadOnlyDictionary<string, object?> entries)
                throw new InvalidOperationException("NeoScript returned an invalid Dictionary value.");
            var result = new Dictionary<string, T>(entries.Count, StringComparer.Ordinal);
            foreach (var pair in entries)
                result.Add(pair.Key, read(pair.Value));
            return result;
        }

        public static IReadOnlyDictionary<TKey, TValue> ReadScriptDictionary<TKey, TValue>(
            object? value, Func<object?, TKey> readKey, Func<object?, TValue> readValue)
            where TKey : notnull
        {
            var result = new Dictionary<TKey, TValue>();
            if (value is NeoScript.RuntimeDictionary runtime)
            {
                foreach (int slot in runtime.Table.Slots())
                    result.Add(readKey(runtime.Table.KeyAt(slot)!), readValue(runtime.Table.ValueAt(slot)));
            }
            else if (value is IEnumerable<KeyValuePair<object, object?>> pairs)
            {
                foreach (var pair in pairs)
                    result.Add(readKey(pair.Key), readValue(pair.Value));
            }
            else if (value is System.Collections.IDictionary dictionary)
            {
                foreach (System.Collections.DictionaryEntry pair in dictionary)
                    result.Add(readKey(pair.Key), readValue(pair.Value));
            }
            else
            {
                throw new InvalidOperationException("NeoScript returned an invalid Dictionary value.");
            }
            return result;
        }

        /// <summary>
        /// A computed Set: the evaluator's entries, each read with the
        /// scalar getter codec, as a snapshot every set implementer's
        /// interface accepts.
        /// </summary>
        public static INeoReadOnlySet<T> ReadScriptSet<T>(object? value, Func<object?, T> read)
        {
            if (value is not IReadOnlyList<object?> entries)
                throw new InvalidOperationException("NeoScript returned an invalid Set value.");
            var result = new T[entries.Count];
            for (int i = 0; i < entries.Count; i++)
                result[i] = read(entries[i]);
            return new NeoScriptSet<T>(result);
        }

        /// <summary>A computed multi-select Enum's option ids as an enum set snapshot.</summary>
        public static NeoReadOnlyEnumSet<TEnum> ReadEnumSet<TEnum>(
            object? value,
            Func<string, TEnum> fromOptionId,
            Func<TEnum, string> toOptionId)
            where TEnum : struct, System.Enum
        {
            if (value is string[] optionIds)
                return new NeoReadOnlyEnumSet<TEnum>(optionIds, fromOptionId, toOptionId);
            if (value is null)
                return new NeoReadOnlyEnumSet<TEnum>(Array.Empty<string>(), fromOptionId, toOptionId);
            if (value is not object?[] entries)
                throw new InvalidOperationException($"ReadEnumSet: value is a {NeoDiagnostic.NameOf(value)}, not a list of option ids.");
            var ids = new string[entries.Length];
            for (int index = 0; index < entries.Length; index++)
            {
                // A query over enum entries yields each as a one-option value.
                ids[index] = entries[index] switch
                {
                    string optionId => optionId,
                    string[] { Length: 1 } single => single[0],
                    object?[] { Length: 1 } wrapped when wrapped[0] is string optionId => optionId,
                    _ => throw new InvalidOperationException(
                        $"ReadEnumSet: entry {index} is {NeoDiagnostic.NameOf(entries[index])}, not an option id."),
                };
            }
            return new NeoReadOnlyEnumSet<TEnum>(ids, fromOptionId, toOptionId);
        }

        public static IReadOnlyList<T> ReadLookupList<T>(
            IList<NeoMember> nodes,
            Func<NeoMember, T> create)
        {
            var values = new List<T>();
            foreach (var node in nodes)
                values.Add(create(node));
            return values;
        }

        public static object? ReadNSProperty(NeoMemberNSProperty member)
        {
            var result = member.Compute();
            result.ThrowIfFailed();
            return result.value;
        }

        public static Sprite? ReadSprite(NeoClient client, object? value)
        {
            return NeoAssetResolver.ResolveSprite(
                client.assetDatabase,
                MemberValueFactory.ToSpriteValue(value));
        }

        /// <summary>
        /// Resolves a required SpriteInfo runtime value. SpriteInfo.Empty is a
        /// present value whose Unity projection is null; every other null or
        /// unresolved value remains a hard contract error.
        /// </summary>
        public static Sprite? ReadRequiredSprite(
            NeoClient client,
            object? value,
            string unresolvedMessage)
        {
            var spriteValue = MemberValueFactory.ToSpriteValue(value);
            if (NeoReadOnlySprite.IsEmptyValue(spriteValue))
                return null;
            return NeoAssetResolver.ResolveSprite(client.assetDatabase, spriteValue)
                ?? throw new InvalidOperationException(unresolvedMessage);
        }

        public static AudioClip? ReadAudioClip(NeoClient client, object? value)
        {
            return NeoAssetResolver.ResolveAudioClip(
                client.assetDatabase,
                MemberValueFactory.ToFileValue(value));
        }

        public static T? ReadNSPropertyClass<T>(
            NeoClient client,
            object? value,
            bool required,
            bool saved,
            Func<NeoClient, NeoMemberClass, T>? readOnlyFactory,
            // Nullable: an Immutable-constrained type (allowedStorage collapse)
            // generates no writable class, so codegen passes null here.
            Func<NeoClient, NeoMemberClassWritable, T>? savedFactory,
            // The class's view over a NeoScript temporary that has not become
            // rows, given `saved` so it picks read-only; null keeps every value
            // on the row path. A row's ownership alone picks its view.
            Func<NeoClient, NeoDetachedValue, bool, T?>? detachedFactory = null,
            string source = "NSProperty getter")
        {
            if (value is null)
            {
                if (required)
                {
                    throw new InvalidOperationException(
                        $"{source} returned null for a required class value.");
                }
                return default;
            }

            if (value is T typed)
                return typed;

            if (value is NeoScript.NeoScriptObject temporary)
            {
                if (temporary.view is { IsDisposed: false } view && view is T typedView)
                    return typedView;
                // A flat clone has no local slots. Materialize before a host
                // takes a view so adoption can retarget that view by row id.
                if (temporary.attachedId is null && temporary.flatClone is null
                    && detachedFactory is not null
                    && detachedFactory(client, temporary, saved) is { } created)
                {
                    temporary.view = created as NeoGeneratedClassValue;
                    return created;
                }
            }

            string? valueId = ValueId(value);
            if (string.IsNullOrEmpty(valueId))
            {
                throw new InvalidOperationException(
                    $"{source} returned a class value without a backing value id. Runtime value type: {NeoDiagnostic.FullNameOf(value)}.");
            }

            if (!client.TryGetValue(valueId, out MemberValue? untypedRow))
            {
                throw new InvalidOperationException(
                    $"{source} returned class value id '{valueId}', but no backing value row exists. Runtime value type: {NeoDiagnostic.FullNameOf(value)}.");
            }

            if (untypedRow is not ObjectMemberValue row)
            {
                throw new InvalidOperationException(
                    $"{source} returned class value id '{valueId}', but the backing row is not an object value. Row type: {NeoDiagnostic.FullNameOf(untypedRow)}.");
            }
            string? classId = ResolveClassValueClassId(client, valueId!, row);
            if (string.IsNullOrEmpty(classId))
            {
                throw new InvalidOperationException(
                    $"{source} returned class value id '{valueId}', but the backing row does not declare a classId and its owning member could not be inferred.");
            }

            // Generated factories memoize by declaration, placement and storage.
            // Check before building a node: a hit must not construct and
            // register a replacement node tree, and a read that repeats every
            // frame (the equipped item, the placement target) then allocates
            // nothing after its first resolution.
            bool hasOwnership = client.TryGetValueOwnership(valueId, out NeoValueOwnership resolvedOwnership);
            NeoValueOwnership nodeOwnership = hasOwnership && resolvedOwnership != NeoValueOwnership.Asset
                ? resolvedOwnership
                : NeoValueOwnership.Asset;
            if (client.TryGetGeneratedClassValue(UnplacedClassMemberId(classId!), valueId!, nodeOwnership, out NeoGeneratedClassValue? cachedValue)
                && cachedValue.classId == classId
                && cachedValue is T cachedTyped)
            {
                return cachedTyped;
            }

            ClassMember member = ClassValueMember(client, valueId!, row, classId!);

            // A read never throws on ownership. A Save/Session/User row reads
            // writable when the class has a writable family; an Asset row reads
            // read-only, even where the declared type is the writable class.
            // The stable-id overlay reports a save-reachable row's ownership
            // directly, and its writable node clone-on-writes on first mutation.
            bool writableRow = nodeOwnership != NeoValueOwnership.Asset;
            // Every view of a Save/Session row shares one registry key, and
            // native receivers and writable parameters resolve through it: the
            // view registered there must be writable.
            if (writableRow && savedFactory is not null)
            {
                return savedFactory(
                    client,
                    new NeoMemberClassWritable(client, member, valueId, nodeOwnership, bindsOnRead: true));
            }

            if (readOnlyFactory is null)
            {
                throw new InvalidOperationException(
                    $"{source} returned {nodeOwnership}-owned class value '{valueId}', which needs a read-only factory. Regenerate the project's C# types with `neo export`.");
            }

            return readOnlyFactory(
                client,
                writableRow
                    ? new NeoMemberClassWritable(client, member, valueId, nodeOwnership, bindsOnRead: true)
                    : new NeoMemberClass(client, member, valueId, NeoValueOwnership.Asset, bindsOnRead: true));
        }

        /// <summary>
        /// Run the placement result constructor just as NeoScript does. Reading
        /// status fields can use the detached value until a caller needs row identity.
        /// </summary>
        public static T ReadPlacementResult<T>(
            NeoClient client,
            NeoPlacementOutcome outcome,
            Func<NeoClient, NeoMemberClass, T> read,
            Func<NeoClient, NeoMemberClassWritable, T> write,
            Func<NeoClient, NeoDetachedValue, bool, T?> detached)
        {
            var ctx = client.RentDirectFunctionContext(NeoValueOwnership.Session);
            object? value = null;
            try
            {
                value = NeoLayerLinkRuntime.ConstructResult(outcome, ctx);
                return ReadRequiredNSPropertyClass(client, value, true, read, write, detached, "placement");
            }
            finally
            {
                client.ReturnDirectFunctionContext(ctx, value);
            }
        }

        public static T ReadRequiredNSPropertyClass<T>(
            NeoClient client,
            object? value,
            bool saved,
            Func<NeoClient, NeoMemberClass, T>? readOnlyFactory,
            Func<NeoClient, NeoMemberClassWritable, T>? savedFactory,
            Func<NeoClient, NeoDetachedValue, bool, T?>? detachedFactory = null,
            string source = "NSProperty getter")
        {
            T? resolved = ReadNSPropertyClass(
                client,
                value,
                true,
                saved,
                readOnlyFactory,
                savedFactory,
                detachedFactory,
                source);
            if (resolved is null)
            {
                throw new InvalidOperationException(
                    $"{source} returned null for a required class value.");
            }
            return resolved;
        }

        /// <summary>The class id a generated view over a pending temporary dispatches on.</summary>
        public static string DetachedClassId(NeoDetachedValue value) =>
            value.Row is not { } row ? value.Temporary!.plan.classId
            : value.Key.memberId == null ? row.inlineFields!.pendingSnapshot!.Source.classId!
            : row.classId!;

        /// <summary>The synthetic placement a class value read by id is viewed through.</summary>
        internal static ClassMember ClassValueMember(
            NeoClient client,
            string valueId,
            ObjectMemberValue row,
            string classId)
        {
            var definition = client.ResolveClassNode(classId);
            if (!definition.DeclaresParam && row.genericBindings is null)
            {
                // The declaration carries the timestamps, but the row id lives on
                // the instance node. Siblings from one construction can share it.
                if (definition.LastUnplacedMember is { } last
                    && last.createdAt.Equals(row.createdAt) && last.updatedAt.Equals(row.updatedAt))
                    return last;
                return definition.LastUnplacedMember = UnplacedClassMember(client, classId, null, row);
            }
            client.TryInferMemberForValueId(valueId, out Member? placement);
            return UnplacedClassMember(client, classId, client.SlotClassArguments(placement as ClassMember, classId), row);
        }

        // One id per class, so a repeated class-value read allocates none.
        private static readonly Dictionary<string, string> unplacedClassMemberIds = new(StringComparer.Ordinal);

        internal static string UnplacedClassMemberId(string classId)
        {
            if (!unplacedClassMemberIds.TryGetValue(classId, out string? id))
                unplacedClassMemberIds[classId] = id = $"__neo_class_value_{classId}";
            return id;
        }

        /// <summary>
        /// The placement of a class value no member holds: constructed,
        /// cloned, or read by id. Every such view of one row shares one
        /// registry key, so NeoScript calling back into the row finds the
        /// generated wrapper C# holds. The row's generic stamp closes its
        /// arguments, so whichever view registers first agrees with the rest.
        /// </summary>
        internal static ClassMember UnplacedClassMember(
            NeoClient client,
            string classId,
            IReadOnlyDictionary<string, TypeBinding>? classArguments,
            MemberValue? row = null)
        {
            return new ClassMember
            {
                id = UnplacedClassMemberId(classId),
                name = "ClassValue",
                kind = MemberKind.Class,
                DeclaredClassId = classId,
                classArguments = NeoGenericResolution.CloseClassArgumentsFromStamp(
                    client,
                    row?.genericBindings, classArguments)
                    is { } arguments ? new Dictionary<string, TypeBinding>(arguments) : null,
                unplaced = true,
                createdAt = row?.createdAt ?? default,
                updatedAt = row?.updatedAt ?? default,
            };
        }

        /// <summary>The node a view over an attached temporary's row reads through.</summary>
        internal static NeoMemberClassWritable ClassValueNode(
            NeoClient client,
            string valueId,
            string classId,
            NeoValueOwnership ownership)
        {
            if (!client.TryGetValue(ownership, valueId, out ObjectMemberValue? row) || row is null)
                throw new InvalidOperationException($"Class value '{valueId}' is not stored.");
            return new NeoMemberClassWritable(
                client,
                ClassValueMember(client, valueId, row, classId),
                valueId,
                ownership);
        }

        public static string? ValueId(object? value)
        {
            if (value is NeoLookupSelection selection)
                return selection.valueId;
            if (value is NeoReference slotReference)
                return slotReference.TargetId;
            if (value is NeoDialogueReference dialogueReference)
                return dialogueReference.Id;
            return value is INeoValueReference reference
                ? reference.valueId
                : null;
        }

        public static string[] ToStringArray(object? value)
        {
            if (value is null)
                return Array.Empty<string>();
            if (value is string[] strings)
                return strings;
            if (value is object?[] objects)
            {
                var values = new List<string>();
                foreach (var item in objects)
                {
                    if (item is string str)
                        values.Add(str);
                }
                return values.ToArray();
            }
            return Array.Empty<string>();
        }

        public static string[] LookupSelectionIds(
            IEnumerable<NeoLookupSelection>? selections)
        {
            if (selections is null)
                return Array.Empty<string>();
            var ids = new List<string>();
            foreach (var selection in selections)
                ids.Add(selection.valueId);
            return ids.ToArray();
        }

        public static string LookupSelectionId(string? valueId)
        {
            if (string.IsNullOrWhiteSpace(valueId))
            {
                throw new InvalidOperationException(
                    "Generated value is not bound to a lookup-selectable value id.");
            }
            return valueId;
        }

        /// <summary>
        /// Flattens a set of <see cref="NeoDialogueReference"/>s to their stored
        /// <c>dialogueId</c>s for serialization (multi-select DialogueLookup).
        /// </summary>
        public static string[] DialogueReferenceIds(
            IEnumerable<NeoDialogueReference>? references)
        {
            if (references is null)
                return Array.Empty<string>();
            var ids = new List<string>();
            foreach (var reference in references)
                ids.Add(reference.Id);
            return ids.ToArray();
        }

        /// <summary>
        /// Creates the generated wrapper for a class-default asset without
        /// inventing a definition value id. Used by grid bindings and editor
        /// asset synchronization for schema-9 class-backed world assets.
        /// </summary>
        public static NeoGeneratedClassValue CreateReadOnlyClassDefault(
            NeoClient client,
            string classId,
            IReadOnlyDictionary<string, ReadOnlyClassFactory> readOnlyFactories)
        {
            if (client == null)
                throw new ArgumentNullException(nameof(client));
            if (string.IsNullOrWhiteSpace(classId))
            {
                throw new ArgumentException("Class id cannot be empty.", nameof(classId));
            }
            if (readOnlyFactories == null)
            {
                throw new ArgumentNullException(nameof(readOnlyFactories));
            }
            if (!readOnlyFactories.TryGetValue(classId, out var factory))
            {
                throw new InvalidOperationException(
                    $"No generated read-only factory exists for class '{classId}'. Regenerate the project's C# types.");
            }

            NeoTimestamp now = NeoTimestamp.Now();
            var member = new ClassMember
            {
                id = $"__neo_class_default:{classId}",
                name = "ClassDefault",
                useDeclarationDefaults = true,
                kind = MemberKind.Class,
                DeclaredClassId = classId,
                defaultValue = new ObjectMemberValueBase
                {
                    classId = classId,
                    value = new Dictionary<string, string>(),
                },
                createdAt = now,
                updatedAt = now,
            };
            object value = factory(client, (NeoMemberClass)NeoMember.Create(client, member, null));
            if (value is not NeoGeneratedClassValue generated)
            {
                throw new InvalidOperationException(
                    $"Generated factory for class '{classId}' did not return a NeoGeneratedClassValue.");
            }
            generated.MarkClassDefaultReference();
            return generated;
        }
    }
}
