// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable

using System;
using System.Collections.Generic;
using UnityEngine;

namespace NeoCompose.Runtime
{
    /// <summary>
    /// The base of every generated project client (<c>MyGameNeo</c>). The
    /// generated class adds only what depends on the project's schema, so an
    /// API added here reaches every project with a package update, without
    /// regenerating.
    /// </summary>
    public abstract class NeoProjectClient : INeoClient
    {
        private readonly IReadOnlyDictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory> readOnlyFactories;
        private readonly IReadOnlyDictionary<string, NeoGeneratedTypesSupport.WritableClassFactory> writableFactories;

        private NeoGeneratedClassValue? lastLinkedValue;
        private string? lastLinkedId;
        private long linkedRevision;
        private object? linkedSchema;
        private IReadOnlyDictionary<string, object?>? singleLink;

        /// <param name="client">The loaded runtime client the project reads and writes through.</param>
        /// <param name="readOnlyFactories">The generated read-only view factories, by class id.</param>
        /// <param name="writableFactories">The generated writable view factories, by class id.</param>
        /// <param name="classIdsByType">The class id of each generated class, by its type.</param>
        protected NeoProjectClient(
            NeoClient client,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory> readOnlyFactories,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.WritableClassFactory> writableFactories,
            IReadOnlyDictionary<Type, string> classIdsByType)
        {
            Client = client ?? throw new ArgumentNullException(nameof(client));
            this.readOnlyFactories = readOnlyFactories;
            this.writableFactories = writableFactories;
            ClassIdsByType = classIdsByType;
            client.RegisterGeneratedClassFactories(readOnlyFactories, writableFactories);
        }

        public NeoClient Client
        {
            get;
        }

        public NeoMemberClass AssetsRoot => Client.AssetsRoot;

        public NeoMemberClassWritable SaveRoot => Client.SaveRoot;

        public NeoMemberClassWritable SessionRoot => Client.SessionRoot;

        public NeoLocalization Localization => Client.Localization;

        public INeoSaveLoader Synchronizer => Client.Synchronizer;

        public INeoApiClient? ApiClient => Client.ApiClient;

        public NeoAuthentication? Authentication => Client.Authentication;

        internal IReadOnlyDictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory> ReadOnlyValueFactories =>
            readOnlyFactories;

        internal IReadOnlyDictionary<Type, string> ClassIdsByType
        {
            get;
        }

        public string SerializeSaveData() => Client.SerializeSaveData();

        /// <inheritdoc cref="INeoClient.CommitAsync"/>
        public Awaitable CommitAsync(bool replaceSnapshot = false, bool forceCapture = false) => Client.CommitAsync(replaceSnapshot, forceCapture);

        public int RunGarbageCollector() => Client.RunGarbageCollector();

        public IReadOnlyList<string> FindUnlinkedSaveValueIds() => Client.FindUnlinkedSaveValueIds();

        /// <inheritdoc cref="NeoClient.RunTransaction"/>
        public void RunTransaction(Action transaction) => Client.RunTransaction(transaction);

        /// <summary>The generated view of the row <paramref name="valueId"/>, or null when it has none.</summary>
        internal object? ResolveValue(string valueId)
        {
            // Primary and linked values often identify the same row at
            // consecutive dialogue nodes. A generated view reads fields live.
            // Never hide a dependency from a tracked read or reuse an overlay.
            if (!Client.ReadsUnobserved || !Client.InfersCommittedParents)
                return NeoGeneratedTypesSupport.ResolveClassValue(Client, valueId, readOnlyFactories, writableFactories);
            long revision = Client.GeneratedViewRevision;
            if (lastLinkedValue is { } cached && lastLinkedId == valueId
                && linkedRevision == revision
                && ReferenceEquals(linkedSchema, Client.SchemaResolution)
                && !cached.IsDisposed && !cached.BackingNode.isDisposed)
                return cached;

            var resolved = NeoGeneratedTypesSupport.ResolveClassValue(Client, valueId, readOnlyFactories, writableFactories);
            if (resolved is NeoGeneratedClassValue view && view.ValueOwnership == NeoValueOwnership.Asset)
            {
                lastLinkedId = valueId;
                lastLinkedValue = view;
                linkedRevision = revision;
                linkedSchema = Client.SchemaResolution;
                singleLink = null;
            }
            return resolved;
        }

        internal IReadOnlyDictionary<string, object?>? SingleLink(string id, object? value)
        {
            if (id != lastLinkedId || value == null || !ReferenceEquals(value, lastLinkedValue))
                return null;
            return singleLink ??= new System.Collections.ObjectModel.ReadOnlyDictionary<string, object?>(
                new Dictionary<string, object?>(1) { [id] = value });
        }

        public virtual void Dispose() => Client.Dispose();

        internal static Type? FindProjectType(string? configuredNamespace, bool allowFallback)
        {
            Type? first = null;
            foreach (Type type in registeredProjects.Keys)
            {
                if (type.IsAbstract || type.ContainsGenericParameters)
                    continue;
                first ??= type;
                if (string.IsNullOrWhiteSpace(configuredNamespace) || type.Namespace == configuredNamespace
                    || (allowFallback && type.FullName?.StartsWith(configuredNamespace + ".", StringComparison.Ordinal) == true))
                    return type;
            }
            return allowFallback ? first : null;
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Func<NeoClient, NeoProjectClient>> registeredProjects = new();

        // A field on the generated partial would also initialize all its factory
        // tables. Check the existing registry before doing any of that work.
        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public static bool IsProjectRegistered(Type projectType) => registeredProjects.ContainsKey(projectType);

        /// <summary>Registers the generated project factory for synchronization and grid authoring.</summary>
        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public static void RegisterProject<T>(Func<NeoClient, T> create) where T : NeoProjectClient =>
            registeredProjects[typeof(T)] = create;

        /// <summary>Constructs the generated project <paramref name="projectType"/> over <paramref name="client"/>, for tooling that finds it by type.</summary>
        internal static NeoProjectClient Construct(Type projectType, NeoClient client)
        {
            if (registeredProjects.TryGetValue(projectType, out var create))
                return create(client);
            throw new InvalidOperationException($"No factory for '{NeoDiagnostic.FullNameOf(projectType)}'. Regenerate the project with Neo CLI 0.111.0 or newer.");
        }
    }
}
