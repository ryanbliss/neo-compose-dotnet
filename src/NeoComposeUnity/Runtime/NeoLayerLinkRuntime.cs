// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System;
using UnityEngine;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;

namespace NeoCompose.Runtime
{
    // A local can reach placement before it has a row. A materialized
    // Session value can also move without first creating a C# view.
    internal readonly struct NeoPlacementEntry
    {
        internal readonly NeoClient Client;
        internal readonly NeoGeneratedClassValue? View;
        private readonly ObjectMemberValue? temporary;
        internal readonly NeoScriptObject? Local;
        internal string? ValueId => temporary?.id ?? View?.valueId;
        internal string? ClassId => Local?.plan.classId ?? temporary?.classId ?? View?.classId;

        private NeoPlacementEntry(NeoClient client, NeoGeneratedClassValue? view, ObjectMemberValue? row, NeoScriptObject? local = null)
        {
            Client = client;
            View = view;
            temporary = row;
            Local = local;
        }

        public static implicit operator NeoPlacementEntry(NeoGeneratedClassValue view) =>
            new(view.Client, view, null);

        internal static NeoPlacementEntry FromScript(object? argument, bool tile, NSGetterEvaluator.Context ctx)
        {
            if (!tile && argument is NeoScriptObject local && CanPlaceLocal(local, ctx))
                return new NeoPlacementEntry(ctx.client, null, null, local);
            if (!tile && argument is not (NeoGeneratedClassValue or NeoScriptObject)
                && NSGetterEvaluator.FindRowReference(argument, ctx) is { ownership: NeoValueOwnership.Session } reference
                && ctx.allocationTracker.IsKnownParentlessAllocatedRoot(reference.valueId)
                && ctx.client.TryGetWritableValue(reference.ownership, reference.valueId, out ObjectMemberValue? row)
                && row.classId is string classId && !row.IsRemoved
                && !ctx.client.TryGetGeneratedClassValue(NeoGeneratedTypesSupport.UnplacedClassMemberId(classId),
                    row.id, reference.ownership, out _))
                return new NeoPlacementEntry(ctx.client, null, row);
            return NeoLayerLinkRuntime.View(argument, ctx);
        }

        private static bool CanPlaceLocal(NeoScriptObject local, NSGetterEvaluator.Context ctx) =>
            local.client == ctx.client && local.owner is null && local.constructorArgs is null
            && local.IsPrivateTo(ctx.allocationTracker)
            && local.plan.directPlacement && !NeedsAttachment(local) && ctx.client.Random.FindInstance(local, null) is null
            && ctx.client.PendingScriptWrites is null && !ctx.client.IsCapturingGetterReads
            && !ctx.client.IsReplayingVirtualInstance && !ctx.client.IsPreparingVariant;

        private static bool NeedsAttachment(NeoScriptObject local)
        {
            for (int i = 0; i < local.SlotCount; i++)
            {
                if (local.State(i) == NeoScriptObject.DefaultSlot)
                    continue;
                if (local.plan.slots[i].kind == NeoGeneratedTypesSupport.DetachedSlotKind.List
                    || local.Slot(i) is NeoScriptObject child
                    && (child.flatClone is null || !child.IsPrivateTo(local.tracker)))
                    return true;
            }
            return false;
        }

        internal NeoGeneratedClassValue RequireView() =>
            View ?? NeoLayerLinkRuntime.View(Client, ValueId!, NeoValueOwnership.Session);
    }

    internal static class NeoLayerLinkRuntime
    {
        internal const string TrySpawnId = "system_fdeabfed-3e78-55ca-b793-3a5e3e5cdad7";
        internal const string TrySetId = "system_5728d83c-cd44-5c7d-a43f-61bf83ca2b91";
        internal const string TrySpawnChildId = "system_767acaf4-4f8c-5fdf-b562-a2e910ad489e";
        private static readonly object ResultSite = new();

        internal static bool TryInvoke(string memberId, object? receiver, object?[] args,
            NSGetterEvaluator.Context ctx, out object? result)
        {
            result = null;
            if (memberId != TrySpawnId && memberId != TrySetId && memberId != TrySpawnChildId)
                return false;
            var cell = NeoGeneratedTypesSupport.ReadVector2IntValue(args[0])
                ?? throw new NSGetterRuntimeError("Placement cell must be a Vector2Int.");
            if (memberId == TrySpawnChildId)
            {
                result = SpawnChild(receiver, cell, args[1], ctx);
                return true;
            }
            NSGetterEvaluator.TrackPlacementAlias(args[1], ctx);
            string? entryId = ctx.client.PendingScriptWrites is null ? null
                : NSGetterEvaluator.FindRowReference(args[1], ctx, observe: false)?.valueId
                    ?? (args[1] as INeoValueReference)?.valueId;
            if (entryId is not null && ctx.client.PendingScriptWrites is { } batch
                && batch.TryGetEntryParent(entryId, out string? pendingParent) && pendingParent is null)
            {
                NeoPlacementOutcome outcome;
                var previousInsertion = batch.Plan.ObjectInsertion;
                string? previousGrid = batch.Plan.PlacementGridId;
                try
                {
                    outcome = NeoPlacementOutcome.Success();
                    batch.Stage(_ =>
                    {
                        using var read = ctx.client.ReadCandidate(batch.Plan);
                        outcome = ctx.client.TryPlaceLayerEntry(View(receiver, ctx), cell, View(args[1], ctx),
                            memberId == TrySetId, preparedPlan: batch.Plan, aliasContext: ctx);
                        if (!outcome.Ok)
                            throw new RejectedPlacement(outcome);
                    });
                    ctx.client.CommitScriptWrites();
                }
                catch (RejectedPlacement rejected)
                {
                    batch.Plan.ObjectInsertion = previousInsertion;
                    batch.Plan.PlacementGridId = previousGrid;
                    outcome = rejected.Outcome;
                }
                catch
                {
                    if (!batch.Plan.Installed)
                    {
                        batch.Plan.ObjectInsertion = previousInsertion;
                        batch.Plan.PlacementGridId = previousGrid;
                    }
                    throw;
                }
                result = ConstructResult(outcome, ctx);
                return true;
            }
            ctx.client.CommitScriptWritesForGrid();
            NeoGeneratedClassValue link = View(receiver, ctx);
            var entry = NeoPlacementEntry.FromScript(args[1], memberId == TrySetId, ctx);
            NeoPlacementOutcome placed = ctx.client.TryPlaceLayerEntry(link, cell, entry, memberId == TrySetId, aliasContext: ctx);
            result = ConstructResult(placed, ctx);
            return true;
        }

        internal static object SpawnChild(object? receiver, Vector2Int cell, object? obj, NSGetterEvaluator.Context ctx)
        {
            NSGetterEvaluator.TrackPlacementAlias(obj, ctx);
            ctx.client.CommitScriptWritesForGrid();
            var outcome = ctx.client.TrySpawnChild(View(receiver, ctx), cell, View(obj, ctx), ctx);
            return ConstructResult(outcome, ctx);
        }

        private sealed class RejectedPlacement : Exception
        {
            internal readonly NeoPlacementOutcome Outcome;
            internal RejectedPlacement(NeoPlacementOutcome outcome) => Outcome = outcome;
        }

        internal static NeoGeneratedClassValue View(object? value, NSGetterEvaluator.Context ctx)
        {
            if (value is NeoGeneratedClassValue generated)
                return generated;
            if (value is NeoScriptObject detached)
                return new PlacementView(ctx.client, detached);
            string? id = NSGetterEvaluator.FindRowIdByReference(value, ctx)
                ?? (value as INeoValueReference)?.valueId;
            if (id is null)
                throw new NSGetterRuntimeError("Layer placement requires a class value with an identity.");
            return View(ctx.client, id, NSGetterEvaluator.FindRowOwnershipByReference(value, ctx));
        }

        internal static NeoGeneratedClassValue View(NeoClient client, string id, NeoValueOwnership? ownership)
        {
            return client.ResolveRegisteredGeneratedClassValue(id, ownership,
                (client, node, readOnly) => new PlacementView(client, node))
                ?? throw new NSGetterRuntimeError($"Layer placement class '{id}' could not be resolved.");
        }

        private sealed class PlacementView : NeoGeneratedClassValue
        {
            internal PlacementView(NeoClient client, NeoMemberClass node)
                : base(client, node, node.ClassId, node.ownership == NeoValueOwnership.Asset) { }
            internal PlacementView(NeoClient client, NeoDetachedValue value)
                : base(client, value, isReadOnly: false) { }
        }

        internal static object ConstructResult(NeoPlacementOutcome result, NSGetterEvaluator.Context ctx)
        {
            if (!NeoGeneratedTypesSupport.TryGetResolvedSite(ctx.client, ResultSite,
                out NeoGeneratedTypesSupport.NeoResolvedDeclaredConstructor resolved))
            {
                resolved = NeoGeneratedTypesSupport.ResolveDeclaredConstructor(ctx.client,
                    new ClassTypeInfo { type = MemberKind.Class, required = true, classId = "system_8244dd57-5f81-569e-96b8-6a4d46dc5e09" },
                    "system_62070d17-25e9-5cca-96a6-da2e97cb15aa", new[] { "ok", "errorCode", "message" },
                    Array.Empty<NeoGeneratedTypesSupport.RuntimeConstructorField>());
                NeoGeneratedTypesSupport.CacheResolvedSite(ctx.client, ResultSite, resolved);
            }
            // The stock result forwards its three arguments unchanged. Authored
            // bodies and computed initializers still run their full construction.
            static bool Forwards(NeoGeneratedTypesSupport.DetachedSlot slot, string parameter) =>
                slot.initializer?.compiled?.instructions is { Length: 1 } body &&
                body[0] is ReturnInstruction { pointer: VariablePointer variable } && variable.variableId == parameter;
            object?[] arguments = resolved.NewArgumentValues();
            arguments[resolved.argumentPositions[0]] = NSGetterEvaluator.Box(result.Ok);
            arguments[resolved.argumentPositions[1]] = result.ErrorCode;
            arguments[resolved.argumentPositions[2]] = result.Message;
            if (!ctx.client.IsReplayingVirtualInstance && !ctx.client.IsPreparingVariant &&
                resolved.metadata.DetachedPlan(ctx.client, resolved.classTypeInfo.classId) is { slots: { Length: 3 } } plan &&
                resolved.link.record is { action: { instructions: { Length: 0 } }, argumentTypes: { Length: 3 } } record &&
                plan.slotByKey.TryGetValue("Ok", out int ok) && plan.slotByKey.TryGetValue("ErrorCode", out int code) &&
                plan.slotByKey.TryGetValue("Message", out int message) &&
                resolved.argumentPositions[0] == 0 && resolved.argumentPositions[1] == 1 && resolved.argumentPositions[2] == 2 &&
                Forwards(plan.slots[ok], "__arg_0__") && Forwards(plan.slots[code], "__arg_1__") && Forwards(plan.slots[message], "__arg_2__"))
            {
                var response = new NeoScriptObject(ctx.client, plan, ctx.allocationTracker) { constructorArgs = arguments, constructor = record };
                response.Slot(ok) = arguments[resolved.argumentPositions[0]];
                response.Slot(code) = result.ErrorCode;
                response.Slot(message) = result.Message;
                response.MarkWritten(ok);
                response.MarkWritten(code);
                response.MarkWritten(message);
                return response;
            }
            return NSGetterEvaluator.ConstructDeclared(resolved, arguments,
                Array.Empty<NeoGeneratedTypesSupport.RuntimeConstructorField>(), ctx,
                evaluateFieldValues: null, replayContext: false)!;
        }
    }
}
