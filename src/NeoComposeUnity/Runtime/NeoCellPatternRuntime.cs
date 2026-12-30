// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable
using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript;
using UnityEngine;

namespace NeoCompose.Runtime
{
    /// <summary>
    /// NeoCellPattern's six native helpers. Results are ordinary detached
    /// patterns built by the declared constructor; a no-op returns its receiver.
    /// </summary>
    internal static class NeoCellPatternRuntime
    {
        internal const string ContainsId = "system_65a16908-05a6-52f9-a467-4e37e95ba0be";
        internal const string CellsId = "system_c72d9b09-fc4c-55db-b763-f1954a536069";
        internal const string WithCenterId = "system_1da9303d-c362-541a-a77b-244fb0ffcbb6";
        internal const string WithoutCenterId = "system_7dce7f78-2c8f-5a1f-aa80-89dc217dcdff";
        internal const string TranslateId = "system_efc67858-0c95-573f-a8a9-d7e07d0a1d55";
        internal const string UnionId = "system_77b14581-e34c-5eb1-a820-788618276e46";

        // Only these System factories depend exclusively on their arguments.
        // Never cache a variable, a user factory, or an arbitrary instance.
        internal static bool IsLiteralPattern(Pointer? expression)
        {
            while (expression is CallFunctionPointer call && call.interfaceMember == null && call.memberKey == null)
            {
                foreach (var arg in call.args)
                    if (arg is not ValuePointer)
                        return false;
                if (call.receiver.IsStatic)
                    return call.memberId is
                    "system_aaad2df6-e31e-5f5d-95b9-e265211faed5" or // Box
                    "system_df8ebca6-a1d1-57c1-8762-227943fc51d8" or // Cross
                    "system_82222600-f67f-5127-bb2d-278381b4ef2f" or // Ring
                    "system_d803cfd5-ce53-57da-abc2-7cd69befeb01" or // Rect
                    "system_ef0d4cbb-7182-5d93-9bb8-60a5a18f81a5"; // Line
                if (call.memberId is not (TranslateId or WithCenterId or WithoutCenterId))
                    return false;
                expression = call.receiver.pointer;
            }
            return false;
        }

        internal static bool Handles(string memberId) => memberId is
            ContainsId or CellsId or WithCenterId or WithoutCenterId or TranslateId or UnionId;

        internal static bool TryInvoke(string memberId, object? receiver, object?[] args, NSGetterEvaluator.Context ctx, out object? result)
        {
            if (!Handles(memberId))
            {
                result = null;
                return false;
            }
            var snapshot = NeoCellPatternOffsets.Snapshot(receiver, ctx);
            Vector2Int[] offsets = snapshot.Values;
            switch (memberId)
            {
                case ContainsId:
                    {
                        Vector2Int offset = Vector(args[0], "Contains offset");
                        result = snapshot.Contains(offset);
                        return true;
                    }
                case CellsId:
                    {
                        Vector2Int origin = Vector(args[0], "Cells origin");
                        var cells = new object?[offsets.Length];
                        for (int i = 0; i < offsets.Length; i++)
                            cells[i] = NeoVectorValues.FromVector2Int(Translated(offsets[i], origin));
                        result = cells;
                        return true;
                    }
                case WithCenterId:
                    result = WithCenter(receiver, offsets, ctx);
                    return true;
                case WithoutCenterId:
                    result = WithoutCenter(receiver, offsets, ctx);
                    return true;
                case TranslateId:
                    result = Translate(receiver, offsets, ctx, Vector(args[0], "Translate offset"));
                    return true;
                case UnionId:
                    result = Union(offsets, ctx, args[0]);
                    return true;
                default:
                    throw new InvalidOperationException($"Cell pattern native member '{memberId}' has no implementation.");
            }
        }

        // The construction site every helper result shares.
        private static readonly object ConstructSite = new();

        internal static object? WithCenter(object? receiver, Vector2Int[] offsets, NSGetterEvaluator.Context ctx)
        {
            if (Array.IndexOf(offsets, Vector2Int.zero) >= 0)
            {
                return receiver;
            }
            var cells = new object?[offsets.Length + 1];
            cells[0] = NeoVectorValues.FromVector2Int(Vector2Int.zero);
            for (int i = 0; i < offsets.Length; i++)
                cells[i + 1] = NeoVectorValues.FromVector2Int(offsets[i]);
            return Construct(cells, ctx);
        }

        internal static object? WithoutCenter(object? receiver, Vector2Int[] offsets, NSGetterEvaluator.Context ctx)
        {
            if (Array.IndexOf(offsets, Vector2Int.zero) < 0)
            {
                return receiver;
            }
            var cells = new List<object?>(offsets.Length);
            for (int i = 0; i < offsets.Length; i++)
            {
                if (offsets[i] != Vector2Int.zero)
                    cells.Add(NeoVectorValues.FromVector2Int(offsets[i]));
            }
            return Construct(cells.ToArray(), ctx);
        }

        internal static object? Translate(object? receiver, Vector2Int[] offsets, NSGetterEvaluator.Context ctx, Vector2Int offset)
        {
            if (offset == Vector2Int.zero)
            {
                return receiver;
            }
            var cells = new object?[offsets.Length];
            for (int i = 0; i < offsets.Length; i++)
                cells[i] = NeoVectorValues.FromVector2Int(Translated(offsets[i], offset));
            return Construct(cells, ctx);
        }

        internal static object? Union(Vector2Int[] offsets, NSGetterEvaluator.Context ctx, object? otherPattern)
        {
            Vector2Int[] other = NeoCellPatternOffsets.Read(otherPattern, ctx);
            var seen = new HashSet<Vector2Int>();
            var cells = new List<object?>(offsets.Length + other.Length);
            Add(offsets);
            Add(other);
            return Construct(cells.ToArray(), ctx);

            void Add(Vector2Int[] source)
            {
                for (int i = 0; i < source.Length; i++)
                {
                    if (seen.Add(source[i]))
                        cells.Add(NeoVectorValues.FromVector2Int(source[i]));
                }
            }
        }

        private static object Construct(object?[] offsets, NSGetterEvaluator.Context ctx)
        {
            if (!NeoGeneratedTypesSupport.TryGetResolvedSite(
                    ctx.client, ConstructSite, out NeoGeneratedTypesSupport.NeoResolvedDeclaredConstructor resolved))
            {
                resolved = NeoGeneratedTypesSupport.ResolveDeclaredConstructor(ctx.client,
                    new ClassTypeInfo { type = MemberKind.Class, required = true, classId = NeoCellPatternOffsets.ClassId },
                    NeoCellPatternOffsets.ConstructorId, new[] { "offsets" }, Array.Empty<NeoGeneratedTypesSupport.RuntimeConstructorField>());
                NeoGeneratedTypesSupport.CacheResolvedSite(ctx.client, ConstructSite, resolved);
            }
            object?[] arguments = resolved.NewArgumentValues();
            arguments[resolved.argumentPositions[0]] = offsets;
            return NSGetterEvaluator.ConstructDeclared(resolved,
                arguments,
                Array.Empty<NeoGeneratedTypesSupport.RuntimeConstructorField>(), ctx,
                evaluateFieldValues: null, replayContext: false)!;
        }

        internal static Vector2Int Translated(Vector2Int offset, Vector2Int by) =>
            new(Coordinate((long)offset.x + by.x, "Translated cell.x"), Coordinate((long)offset.y + by.y, "Translated cell.y"));

        private static int Coordinate(long value, string name)
        {
            if (value < int.MinValue)
                throw new NSGetterRuntimeError($"{name} is below the supported integer range.");
            if (value > int.MaxValue)
                throw new NSGetterRuntimeError($"{name} exceeds the supported integer range.");
            return (int)value;
        }

        private static Vector2Int Vector(object? value, string name) =>
            NeoGeneratedTypesSupport.ReadVector2IntValue(value)
                ?? throw new NSGetterRuntimeError($"{name} must be a Vector2Int.");
    }
}
