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

        internal static NeoPlacementEntry FromScript(object? argument, bool tile, NSGetterEvaluator.Context ctx, CallFunctionPointer? site = null)
        {
            if (tile && argument is NeoScriptObject fresh && IsTemporaryTile(fresh, ctx, site))
                return new NeoPlacementEntry(ctx.client, null, null, fresh);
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
            // Building a generated view can detach it from its script local.
            // Register the local before the placement moves its Session row.
            if (tile && argument is NeoScriptObject held)
            {
                string id = NSGetterEvaluator.AttachDetached(held, ctx);
                NSGetterEvaluator.RememberAttachedObject(held, id, ctx);
            }
            return NeoLayerLinkRuntime.View(argument, ctx);
        }

        // Only a direct constructor argument is disposable. A variable, even
        // a private local, can still be read after the call and must follow
        // the placed tile's identity. Keep custom construction on that path too.
        private static bool IsTemporaryTile(NeoScriptObject fresh, NSGetterEvaluator.Context ctx, CallFunctionPointer? site) =>
            site is { args.Length: 2 }
                && site.args[1] is FunctionPointer { function: ClassConstructorFunction { info.fields.Length: 0 } }
                && fresh.client == ctx.client && fresh.IsPrivateTo(ctx.allocationTracker)
                && fresh.owner == null && fresh.constructor == null && fresh.constructorArgs == null && fresh.flatClone == null
                && !fresh.plan.hasInitializers && fresh.plan.runtimePlan.stored.Count == 1
                && fresh.plan.slots is { Length: 1 } && fresh.plan.slots[0] is { schemaKey: "Cell", member: Vector2IntMember }
                && fresh.NextActiveSlot(0) == fresh.SlotCount;

        private static bool CanPlaceLocal(NeoScriptObject local, NSGetterEvaluator.Context ctx) =>
            local.client == ctx.client && local.owner is null && local.constructorArgs is null
            && local.IsPrivateTo(ctx.allocationTracker)
            && local.plan.directPlacement && !NeedsAttachment(local) && ctx.client.Random.FindInstance(local, null) is null
            && ctx.client.CanReadPrivatePlacement
            && !ctx.client.IsReplayingVirtualInstance && !ctx.client.IsPreparingVariant;

        private static bool NeedsAttachment(NeoScriptObject local)
        {
            for (int i = local.NextActiveSlot(0); i < local.SlotCount; i = local.NextActiveSlot(i + 1))
            {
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
            NSGetterEvaluator.Context ctx, out object? result,
            NeoScriptScope? caller = null, CallFunctionPointer? site = null)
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
                var outcome = StagePlacement(batch, receiver, cell, args[1], memberId == TrySetId, ctx);
                result = ConstructResult(outcome, ctx, caller, site);
                return true;
            }
            ctx.client.CommitScriptWritesForGrid();
            NeoGeneratedClassValue link = View(receiver, ctx);
            var entry = NeoPlacementEntry.FromScript(args[1], memberId == TrySetId, ctx, site);
            NeoPlacementOutcome placed = ctx.client.TryPlaceLayerEntry(link, cell, entry, memberId == TrySetId, aliasContext: ctx);
            result = ConstructResult(placed, ctx, caller, site);
            return true;
        }

        private static NeoPlacementOutcome StagePlacement(NeoWriteBatch batch, object? receiver, Vector2Int cell,
            object? value, bool tile, NSGetterEvaluator.Context ctx)
        {
            NeoPlacementOutcome outcome;
            var previousInsertion = batch.Plan.ObjectInsertion;
            string? previousGrid = batch.Plan.PlacementGridId;
            try
            {
                outcome = NeoPlacementOutcome.Success();
                batch.Stage(_ =>
                {
                    outcome = ctx.client.TryPlaceLayerEntry(View(receiver, ctx), cell, View(value, ctx),
                        tile, preparedPlan: batch.Plan, aliasContext: ctx);
                    if (!outcome.Ok)
                        throw new RejectedPlacement(outcome);
                });
                batch.Placed();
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
            ctx.client.CommitScriptMoves();
            return outcome;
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

        // Resolve the loaded constructor and its field forwarding once per
        // schema. Changes to either still select the authored implementation.
        private sealed class ResultLayout
        {
            internal readonly NeoGeneratedTypesSupport.NeoResolvedDeclaredConstructor resolved;
            internal readonly NeoGeneratedTypesSupport.DetachedClassPlan? plan;
            internal readonly int ok, code, message;

            internal ResultLayout(NeoClient client)
            {
                resolved = NeoGeneratedTypesSupport.ResolveDeclaredConstructor(client,
                    new ClassTypeInfo { type = MemberKind.Class, required = true, classId = "system_8244dd57-5f81-569e-96b8-6a4d46dc5e09" },
                    "system_62070d17-25e9-5cca-96a6-da2e97cb15aa", new[] { "ok", "errorCode", "message" },
                    Array.Empty<NeoGeneratedTypesSupport.RuntimeConstructorField>());
                static bool Forwards(NeoGeneratedTypesSupport.DetachedSlot slot, string parameter) =>
                    slot.initializer?.compiled?.instructions is { Length: 1 } body &&
                    body[0] is ReturnInstruction { pointer: VariablePointer variable } && variable.variableId == parameter;
                if (resolved.metadata.DetachedPlan(client, resolved.classTypeInfo.classId) is { slots: { Length: 3 } } shape &&
                    resolved.link.record is { action: { instructions: { Length: 0 } }, argumentTypes: { Length: 3 } } &&
                    shape.slotByKey.TryGetValue("Ok", out ok) && shape.slotByKey.TryGetValue("ErrorCode", out code) &&
                    shape.slotByKey.TryGetValue("Message", out message) &&
                    resolved.argumentPositions[0] == 0 && resolved.argumentPositions[1] == 1 && resolved.argumentPositions[2] == 2 &&
                    Forwards(shape.slots[ok], "__arg_0__") && Forwards(shape.slots[code], "__arg_1__") && Forwards(shape.slots[message], "__arg_2__"))
                    plan = shape;
            }
        }

        internal static object ConstructResult(NeoPlacementOutcome result, NSGetterEvaluator.Context ctx,
            NeoScriptScope? caller = null, CallFunctionPointer? site = null)
        {
            if (!NeoGeneratedTypesSupport.TryGetResolvedSite(ctx.client, ResultSite, out ResultLayout layout))
            {
                layout = new ResultLayout(ctx.client);
                NeoGeneratedTypesSupport.CacheResolvedSite(ctx.client, ResultSite, layout);
            }
            var resolved = layout.resolved;
            if (layout.plan is { } plan && !ctx.client.IsReplayingVirtualInstance && !ctx.client.IsPreparingVariant)
            {
                if (caller?.ReadsOnlyResultFields(site) == true)
                    return result;
                var record = resolved.link.record!;
                int ok = layout.ok, code = layout.code, message = layout.message;
                object?[] values = resolved.NewArgumentValues();
                values[resolved.argumentPositions[0]] = NSGetterEvaluator.Box(result.Ok);
                values[resolved.argumentPositions[1]] = result.ErrorCode;
                values[resolved.argumentPositions[2]] = result.Message;
                var response = new NeoScriptObject(ctx.client, plan, ctx.allocationTracker) { constructorArgs = values, constructor = record };
                response.Slot(ok) = values[resolved.argumentPositions[0]];
                response.Slot(code) = result.ErrorCode;
                response.Slot(message) = result.Message;
                response.MarkWritten(ok);
                response.MarkWritten(code);
                response.MarkWritten(message);
                return response;
            }
            object?[] arguments = resolved.NewArgumentValues();
            arguments[resolved.argumentPositions[0]] = NSGetterEvaluator.Box(result.Ok);
            arguments[resolved.argumentPositions[1]] = result.ErrorCode;
            arguments[resolved.argumentPositions[2]] = result.Message;
            return NSGetterEvaluator.ConstructDeclared(resolved, arguments,
                Array.Empty<NeoGeneratedTypesSupport.RuntimeConstructorField>(), ctx,
                evaluateFieldValues: null, replayContext: false)!;
        }
    }
}
