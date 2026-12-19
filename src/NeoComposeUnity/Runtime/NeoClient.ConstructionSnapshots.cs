// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;

namespace NeoCompose.Runtime
{
    public partial class NeoClient
    {
        // P130 §2. A variant composes declarative layers over its root's
        // construction output. Switching variants retires one layer and
        // composes another without rerunning the receiver constructor, so a
        // root of a class with variants keeps the temporary graph its
        // construction produced, before any layer. A nested root its enclosing
        // construction already built inline reuses those rows; any other nested
        // root keeps a snapshot too, so a swap reruns no constructor at all.
        // The snapshot lives exactly as long as the installed expansion that took it.
        internal sealed class ConstructionSnapshot
        {
            internal readonly ObjectMemberValue Inputs;
            internal readonly ObjectMemberValue Root;
            internal readonly ClassMember Member;
            internal readonly List<MemberValue> Rows;
            internal readonly List<DeclarativeReplayWrite> DeclarativeAnswers;
            // The construction read its random identity, so only its own root
            // may reuse its rows. It is kept here because a restore reads no
            // identity, and the expansion's own flag also counts its layers' reads.
            internal readonly bool IdentitySensitive;

            internal ConstructionSnapshot(ObjectMemberValue inputs, ObjectMemberValue root, ClassMember member, List<MemberValue> rows, List<DeclarativeReplayWrite> declarativeAnswers, bool identitySensitive)
            {
                Inputs = inputs;
                Root = root;
                Member = member;
                Rows = rows;
                DeclarativeAnswers = declarativeAnswers;
                IdentitySensitive = identitySensitive;
            }
        }

        /// <summary>
        /// A nested root's construction as its enclosing construction already
        /// ran it: the call inside the enclosing constructor, with the same
        /// recipe the nested root stores. Its independent replay reuses those
        /// rows rather than running the constructor again.
        /// </summary>
        internal sealed class InlineConstruction
        {
            internal readonly ObjectMemberValue Root;
            internal readonly List<DeclarativeReplayWrite> DeclarativeAnswers;

            internal InlineConstruction(ObjectMemberValue root, List<DeclarativeReplayWrite> declarativeAnswers)
            {
                Root = root;
                DeclarativeAnswers = declarativeAnswers;
            }

            internal NeoGeneratedTypesSupport.RuntimeConstructedClassValue Reuse(NeoClient client)
            {
                client.declarativeReplayWrites?.AddRange(DeclarativeAnswers);
                return new NeoGeneratedTypesSupport.RuntimeConstructedClassValue(Root,
                    NeoGeneratedTypesSupport.UnplacedClassMember(client, Root.classId!, null, Root));
            }
        }

        private readonly Dictionary<string, ConstructionSnapshot> constructionSnapshots = new(StringComparer.Ordinal);
        private HashSet<string>? variantClassIds;

        // Keep a bounded set of immutable construction inputs per client.
        // Each restore still builds independent rows and listeners.
        private long hostInvocations;
        private const int RecipeLimit = 8;
        private readonly List<VariantRecipe> variantRecipes = new();
        private int nextRecipe;

        private sealed class VariantRecipe
        {
            internal readonly ConstructionSnapshot Snapshot;
            internal readonly int Partition;
            internal readonly long Locale;
            internal readonly List<MemberValue> Sources = new();

            internal VariantRecipe(NeoClient client, ConstructionSnapshot snapshot)
            {
                Snapshot = snapshot;
                Partition = client.ValuePartitionEpoch;
                Locale = client.Localization.Revision;
            }
        }

        internal ConstructionSnapshot? RepeatedVariant(ObjectMemberValue root)
        {
            if (root.instanceVariantId is not string id)
                return null;
            for (int i = 0; i < variantRecipes.Count; i++)
            {
                VariantRecipe recipe = variantRecipes[i];
                if (recipe.Snapshot.Inputs.instanceVariantId != id)
                    continue;
                if (ConstructorInputsDidChange(recipe.Snapshot.Inputs, root)
                    || recipe.Partition != ValuePartitionEpoch || recipe.Locale != Localization.Revision)
                    break;
                foreach (var source in recipe.Sources)
                    if (!ReferenceEquals(ResolveValueRow(source.id), source))
                        return null;
                return recipe.Snapshot;
            }
            return null;
        }

        private void RememberVariant(ConstructionSnapshot snapshot, HashSet<string> reads)
        {
            if (snapshot.Inputs.instanceVariantId is not string id)
                return;
            if (snapshot.Rows.Count > 256 || reads.Count > 512)
                return;
            string? definition = variants.GetValueOrDefault(id)?.valueId;
            var recipe = new VariantRecipe(this, snapshot);
            foreach (string dependency in reads)
            {
                string source = DependencyValueId(dependency);
                if (IsScopeAllocation(source))
                    continue;
                var asset = data.values.GetValueOrDefault(source);
                // A variant's own expanded overrides can have Session storage.
                // Reuse only the definition's virtual rows. RepeatedVariant
                // checks each row by identity, including any later shadow.
                if (asset == null && TryVirtualValue(source, out var value)
                    && (value.owner == NeoValueOwnership.Asset
                        || TryFootprintRoot(source, out var root) && root == definition))
                    asset = value.row;
                if (asset == null || sessionData.values.ContainsKey(source) || saveData.values.ContainsKey(source)
                    || userSource.userData.values.ContainsKey(source))
                    return;
                if (source == dependency || !reads.Contains(source))
                    recipe.Sources.Add(asset);
            }
            for (int i = 0; i < variantRecipes.Count; i++)
                if (variantRecipes[i].Snapshot.Inputs.instanceVariantId == id)
                {
                    variantRecipes[i] = recipe;
                    return;
                }
            if (variantRecipes.Count < RecipeLimit)
                variantRecipes.Add(recipe);
            else
            {
                variantRecipes[nextRecipe] = recipe;
                nextRecipe = (nextRecipe + 1) % RecipeLimit;
            }
        }

        /// <summary>Every run of a sparse root's constructor, as opposed to a restored snapshot.</summary>
        internal int VirtualConstructionCount
        {
            get;
            private set;
        }

        private readonly Dictionary<string, int> constructorRuns = new(StringComparer.Ordinal);

        /// <summary>Runs of the class's declared constructor chain, live or replayed, nested ones included.</summary>
        internal int ConstructorRunCount(string classId) => constructorRuns.GetValueOrDefault(classId);

        internal void CountConstructorRun(string classId) => constructorRuns[classId] = ConstructorRunCount(classId) + 1;

        private bool HasVariants(string? classId)
        {
            if (classId is null || data.variants is not { Count: > 0 } variants)
                return false;
            if (variantClassIds is null)
            {
                variantClassIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (VariantRecord record in variants.Values)
                    variantClassIds.Add(record.classId);
            }
            return variantClassIds.Contains(classId);
        }

        /// <summary>
        /// The snapshot of the root's construction when its constructor inputs
        /// are unchanged: the one this replay's candidate took, or the installed one.
        /// </summary>
        private ConstructionSnapshot? RestorableConstruction(ObjectMemberValue root)
        {
            ConstructionSnapshot? snapshot = null;
            if (candidateReplay?.Constructions.TryGetValue(root.id, out snapshot) != true)
                constructionSnapshots.TryGetValue(root.id, out snapshot);
            return snapshot is null || ConstructorInputsDidChange(snapshot.Inputs, root) ? null : snapshot;
        }

        /// <summary>The root's construction output as temporary rows, restored from its snapshot.</summary>
        private NeoGeneratedTypesSupport.RuntimeConstructedClassValue RestoreConstruction(ConstructionSnapshot snapshot)
        {
            if (candidateReplay is { } candidate)
            {
                // A snapshot contains only the temporary Session rows captured
                // during construction. Candidate writes replace a row in the
                // overlay, so untouched rows can stay in the snapshot.
                foreach (MemberValue row in snapshot.Rows)
                    candidate.ValidateAllocation(NeoValueOwnership.Session, row.id);
                foreach (MemberValue row in snapshot.Rows)
                    candidate.SetAllocation(row.id, row);
            }
            else
            {
                var plan = new NeoWritePlan(this);
                foreach (MemberValue row in snapshot.Rows)
                    plan.Set(NeoValueOwnership.Session, CloneRowForWrite(row));
                plan.Commit();
            }
            // Independent child roots need the same declarative answers as a fresh replay.
            declarativeReplayWrites?.AddRange(snapshot.DeclarativeAnswers);
            if (ResolveValueRow(snapshot.Root.id) is not ObjectMemberValue restored)
                throw new InvalidOperationException($"Construction snapshot for '{snapshot.Inputs.id}' lost its root row.");
            return new NeoGeneratedTypesSupport.RuntimeConstructedClassValue(restored, snapshot.Member);
        }

        /// <summary>
        /// Keeps the temporary graph a construction just produced, for a class
        /// with variants or a nested root its enclosing replay will expand again.
        /// </summary>
        private ConstructionSnapshot? TakeConstructionSnapshot(
            ObjectMemberValue root, NeoGeneratedTypesSupport.RuntimeConstructedClassValue constructed, bool identitySensitive, bool nested)
        {
            if (!(nested || HasVariants(root.classId)) || replayAllocationScope is not { } scope)
                return null;
            var rows = new List<MemberValue>(scope.Ids.Count);
            foreach (string id in scope.Ids)
            {
                MemberValue? row = candidateReplay is not null
                    ? candidateReplay.Allocations.GetValueOrDefault(id)
                    : sessionData.values.GetValueOrDefault(id);
                // A candidate owns its temporary rows. Applying another layer
                // replaces them in the overlay, just as RestoreConstruction does.
                if (row is not null)
                    rows.Add(candidateReplay == null ? CloneRowForWrite(row) : row);
            }
            return new ConstructionSnapshot((ObjectMemberValue)CloneRowForWrite(root), constructed.value, constructed.member, rows, new List<DeclarativeReplayWrite>(declarativeReplayWrites!), identitySensitive);
        }

        private void InstallConstructionSnapshot(string rootId, ConstructionSnapshot? snapshot)
        {
            if (snapshot is null)
                constructionSnapshots.Remove(rootId);
            else
                constructionSnapshots[rootId] = snapshot;
        }

        /// <summary>
        /// A construction change other than the applied variant, which layers
        /// over the output. A variant-built root's recipe is its variant: the
        /// constructor pair a swap stamps on it is never read.
        /// </summary>
        private static bool ConstructorInputsDidChange(ObjectMemberValue before, ObjectMemberValue after) =>
            after.classId != before.classId
            || after.instanceVariantId != before.instanceVariantId
            || after.instanceVariantRowValueId != before.instanceVariantRowValueId
            || (after.instanceVariantId is null && ConstructorCallDidChange(before, after))
            || after.HasPayload != before.HasPayload
            || !TypeBinding.BindingsEqual(after.genericBindings, before.genericBindings);

        private static bool ConstructorCallDidChange(ObjectMemberValue before, ObjectMemberValue after) =>
            after.instanceConstructorId != before.instanceConstructorId
            || !NeoSemanticJson.MapsEqual(after.constructorArgs, before.constructorArgs);

    }
}
