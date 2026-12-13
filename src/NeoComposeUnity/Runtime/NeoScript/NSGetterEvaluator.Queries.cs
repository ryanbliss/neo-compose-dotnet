// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using NeoCompose.Runtime.NeoScript.Hashing;
using NeoCompose.Runtime.NeoScript.Numerics;
using NeoCompose.Runtime.NeoScript.Ordering;

namespace NeoCompose.Runtime.NeoScript
{
    public static partial class NSGetterEvaluator
    {
        // A query holds the collection identity, not its current membership.
        // A new cursor takes that snapshot on the first MoveNext.
        private static EnumerableQuery HoldQuerySource(object? source, Context ctx)
        {
            var query = QueryEnumerable(source, ctx);
            if (query.Source is ScriptSequence script)
                RequireSequenceClient(script.Owner, ctx);
            if (query.Source is object?[] list)
                CaptureRuntimeList(list, ctx);
            ctx.allocationTracker.MarkEscaped(query.Source, ctx);
            return query;
        }

        private static object? OpenQuerySource(EnumerableQuery query, Context ctx) =>
            AcquireSequenceCursor(RuntimeCollection(query.Source, ctx), query.ElementType, ctx);

        // Count evaluates projections, Any may use a cheap length. Neither
        // requires a sort to compute the size of an ordered window.
        private static int? QuerySize(EnumerableQuery input, bool cheap, Context ctx)
        {
            var previous = ctx.client.ActiveSequenceOwners;
            try
            {
                if (input.Source is ScriptSequence script)
                    RequireSequenceClient(script.Owner, ctx);
                else if (input.Source is object?[] list && RuntimeCollection(list, ctx) is object?[] items)
                    return items.Length;
                if (input.Source is QuerySequence q)
                {
                    q.Dependencies?.Enter(ctx.client);
                    if (q.Window?.Count == 0)
                        return 0;
                    if (q.Order is not null || (cheap && q.Op is "Select" or "Reverse" or "Skip" or "Take"))
                    {
                        if (QuerySize(q.Order?.Source ?? q.Source, cheap, ctx) is not int size)
                            return null;
                        if (q.Window is { } window)
                            return Math.Max(0, Math.Min(size - window.Start, window.Count));
                        if (q.Order is null && q.Op == "Skip")
                            return Math.Max(0, size - q.Count);
                        if (q.Order is null && q.Op == "Take")
                            return Math.Min(size, q.Count);
                        return size;
                    }
                }
                if (cheap)
                    return null;
                int length = 0;
                var cursor = new CollectionCursor(input, ctx);
                try
                {
                    while (cursor.MoveNextUnresolved())
                        length++;
                    return length;
                }
                catch (Exception error) when (cursor.CaptureFailure(error)) { throw; }
                finally { cursor.Dispose(); }
            }
            finally { ctx.client.ActiveSequenceOwners = previous; }
        }

        // Contains can ignore ordering only when the whole source is visible.
        private static object? UnorderedInput(object? collection, Context ctx)
        {
            while (collection is EnumerableQuery { Source: QuerySequence { Window: null, Order: { } order } q })
            {
                RequireSequenceClient(q.Owner, ctx);
                q.Dependencies?.Enter(ctx.client);
                collection = new EnumerableQuery(RuntimeCollection(order.Source.Source, ctx), order.Source.ElementType);
            }
            return collection;
        }

        private static bool QueryEndpoint(EnumerableQuery input, bool last, Context ctx, out object? result)
        {
            result = null;
            var previous = ctx.client.ActiveSequenceOwners;
            try
            {
                if (input.Source is QuerySequence q)
                {
                    RequireSequenceClient(q.Owner, ctx);
                    q.Dependencies?.Enter(ctx.client);
                    if (q.Order is { } order)
                    {
                        if (q.Window is { } range)
                        {
                            var slice = order.Sort(ctx, last ? range : (range.Start, Math.Min(1, range.Count)), last);
                            if (slice.Length == 0)
                                return false;
                            result = slice[0];
                            return true;
                        }
                        PreparedCollectionCallback unused = default;
                        return order.Extreme(ctx, last, false, ref unused, out result);
                    }
                    if (q.Op == "Reverse")
                        return QueryEndpoint(q.Source, !last, ctx, out result);
                    if (q.Op == "Select")
                    {
                        if (!QueryEndpoint(q.Source, last, ctx, out object? item))
                            return false;
                        result = q.Callback!.Invoke(ctx, item);
                        return true;
                    }
                    if (last && q.Op == "Where" && q.Source.Source is object?[])
                    {
                        var snapshot = new CollectionSnapshot();
                        snapshot.Take(RuntimeCollection(q.Source.Source, ctx), ctx);
                        try
                        {
                            for (int i = snapshot.Count - 1; i >= 0; i--)
                            {
                                object? entry = snapshot.Resolve(i, ctx);
                                if (!q.Callback!.Test(ctx, entry))
                                    continue;
                                result = entry;
                                return true;
                            }
                            return false;
                        }
                        finally { snapshot.Clear(); }
                    }
                }
                var cursor = new CollectionCursor(new EnumerableQuery(RuntimeCollection(input.Source, ctx), input.ElementType), ctx);
                bool found = false;
                try
                {
                    while (cursor.MoveNextUnresolved())
                    {
                        found = true;
                        result = cursor.ResolveEntry(ctx);
                        if (!last)
                            break;
                    }
                    return found;
                }
                catch (Exception error) when (cursor.CaptureFailure(error)) { throw; }
                finally { cursor.Dispose(); }
            }
            finally { ctx.client.ActiveSequenceOwners = previous; }
        }

        private static object? ElementAt(object? collection, int index, Context ctx)
        {
            var previous = ctx.client.ActiveSequenceOwners;
            try
            {
                if (index >= 0 && collection is EnumerableQuery { Source: QuerySequence query } source)
                {
                    RequireSequenceClient(query.Owner, ctx);
                    query.Dependencies?.Enter(ctx.client);
                    if (query.Op == "Select")
                        return query.Callback!.Invoke(ctx, ElementAt(query.Source, index, ctx));
                    if (index == 0 && query.Order is not null && query.Window is null)
                    {
                        if (QueryEndpoint(source, false, ctx, out object? first))
                            return first;
                        index = -1;
                    }
                }
                return ReadAt(collection, index, ctx);
            }
            finally { ctx.client.ActiveSequenceOwners = previous; }
        }

        private static object? ReadAt(object? collection, int index, Context ctx)
        {
            if (index >= 0)
            {
                if (collection is EnumerableQuery { Source: QuerySequence { Order: { } order } q })
                {
                    var (start, count) = q.Window ?? (0, int.MaxValue);
                    if (index < count)
                    {
                        var window = order.Sort(ctx, (start + index, 1));
                        if (window.Length != 0)
                            return window[0];
                    }
                }
                else
                {
                    var cursor = new CollectionCursor(collection, ctx);
                    try
                    {
                        while (cursor.MoveNextUnresolved())
                            if (index-- == 0)
                                return cursor.ResolveEntry(ctx);
                    }
                    catch (Exception error) when (cursor.CaptureFailure(error)) { throw; }
                    finally { cursor.Dispose(); }
                }
            }
            throw new NSGetterRuntimeError("Specified argument was out of the range of valid values. (Parameter 'index')", NeoErrorContract.NeoArgumentOutOfRangeError);
        }

        // The creating function's pooled scope and execution context may have
        // been reused by the time a consumer asks for the first entry.
        private sealed class QueryCallback
        {
            private readonly FunctionWithReturnType body;
            private readonly NeoScriptScope scope;
            private readonly object? receiver;
            private readonly object? root;
            private readonly bool dynamicRoot;
            private readonly TypeInfo[]? typeArguments;

            internal QueryCallback(FunctionWithReturnType body, NeoScriptScope parent, Context ctx)
            {
                this.body = body;
                receiver = ClosureThis(ctx);
                dynamicRoot = NeoScriptValueMarshaller.IsContextRoot(ctx.rootValue);
                root = dynamicRoot ? null : ctx.rootValue;
                typeArguments = ctx.functionTypeArguments is { } args ? (TypeInfo[])args.Clone() : null;
                var layout = body.scopeLayout ??= new NeoScriptScopeLayout(body);
                var bindings = layout.CaptureQuery(body.instructions, parent);
                bindings.Remove("__context__");
                bindings.Remove("__root__");
                foreach (object? value in bindings.Values)
                    if (value is object?[] list)
                        CaptureRuntimeList(list, ctx);
                if (bindings.Count != 0)
                    ctx.allocationTracker.MarkCaptured(bindings, ctx);
                scope = new NeoScriptScope(bindings);
            }

            internal object? Invoke(Context ctx, object? entry, object? second = null, bool pair = false)
            {
                object? previousRoot = ctx.rootValue;
                int frame = ctx.EnterThis(receiver);
                try
                {
                    ctx.BindRoot(dynamicRoot ? NeoScriptValueMarshaller.ResolveRoot(ctx.client, ctx) : root);
                    ctx.BindFunctionTypeArguments(typeArguments);
                    scope["__context__"] = ctx.contextValue;
                    scope["__root__"] = ctx.rootValue;
                    var callback = new PreparedCollectionCallback(body, scope, ctx, true, CollectionCallbackReturnContract.Projection);
                    try
                    {
                        object? value = pair ? callback.ProjectPair(entry, second) : callback.Project(default, entry);
                        callback.CompleteOperator(value);
                        return value;
                    }
                    catch (Exception error) when (ctx.trace.Attach(error)) { throw; }
                    finally { callback.Dispose(); }
                }
                finally
                {
                    scope.Remove("__context__");
                    scope.Remove("__root__");
                    ctx.BindRoot(previousRoot);
                    ctx.ExitFunction(frame);
                }
            }

            internal bool Test(Context ctx, object? entry) =>
                Invoke(ctx, entry) is bool result ? result : throw new NSGetterRuntimeError("Collection predicate must return bool.");
        }

        private sealed class QuerySequence : ScriptSequence
        {
            // Cursor operations nest on the host stack, as do terminal shortcuts.
            private readonly int depth;
            internal readonly string Op;
            internal readonly EnumerableQuery Source;
            internal readonly EnumerableQuery? Other;
            internal readonly int Count;
            internal readonly QueryCallback? Callback;
            internal readonly TypeBinding? ComparisonType;
            internal readonly object? Comparer;
            internal readonly QueryOrder? Order;
            internal readonly (int Start, int Count)? Window;

            internal QuerySequence(string op, object? collection, TypeInfo element, FunctionWithReturnType? callback,
                NeoScriptScope scope, Context ctx, FunctionCollectionQueryInfo? info = null)
                : base(ctx.client, CloseContextType(element, ctx))
            {
                Op = op;
                Source = HoldQuerySource(collection, ctx);
                if (info?.countPointer is { } count)
                    Count = Math.Max(0, NeoInt32.Wrap(Number(EvalPointer(count, scope, ctx)!)));
                if (info?.otherPointer is { } other)
                    Other = HoldQuerySource(EvalPointer(other, scope, ctx), ctx);
                depth = 1 + Math.Max((Source.Source as QuerySequence)?.depth ?? 0, (Other?.Source as QuerySequence)?.depth ?? 0);
                if (depth > 64)
                    throw new NSGetterRuntimeError("NeoScript query depth exceeded 64 operators.");
                if (callback is not null)
                    Callback = new QueryCallback(callback, scope, ctx);
                if ((info?.ordering?.type ?? info?.equality?.type) is { } type)
                    ComparisonType = RuntimeTypeOf(CloseContextType(type, ctx));
                if (op is "OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending")
                {
                    ComparisonType ??= RuntimeTypeOf(CloseContextType(callback!.typeInfo!, ctx));
                    var previous = op is "ThenBy" or "ThenByDescending"
                        ? (Source.Source as QuerySequence)?.Order ?? throw new NSGetterRuntimeError($"{op} requires an ordered result.")
                        : null;
                    Order = new QueryOrder(this, previous);
                }
                else if (op is "Skip" or "Take" && Source.Source is QuerySequence prior &&
                    (prior.Order is not null || (prior.Callback is not null && prior.Source.Source is object?[] && (prior.Op == "Select" || prior.Window.HasValue))))
                {
                    Order = prior.Order;
                    if (Order is null)
                    {
                        Source = prior.Source;
                        Callback = prior.Callback;
                    }
                    var (start, length) = prior.Window ?? (0, int.MaxValue);
                    int amount = Math.Min(Count, length);
                    Window = Order is not null && op == "Skip" && Count == 0
                        ? prior.Window
                        : op == "Skip" ? (start + amount, length - amount) : (start, amount);
                }
                if ((Window.HasValue || op is "ThenBy" or "ThenByDescending" or "Skip") && collection is EnumerableQuery { Source: QuerySequence { Dependencies: { } dependencies } })
                    (Dependencies ??= new()).Inherit(dependencies);
                if ((info?.ordering?.comparer ?? info?.equality?.comparer) is { } comparer)
                {
                    Comparer = EvalPointer(comparer, scope, ctx);
                    ctx.allocationTracker.MarkEscaped(Comparer, ctx);
                }
            }

            protected override ScriptCursor CreateCursor(Context ctx) => new QueryCursor(this);
        }

        // ThenBy adds one level without enumerating or re-sorting its parent.
        // Skip/Take select a range on the same stable ordering.
        private sealed class QueryOrder
        {
            private readonly QuerySequence level;
            private readonly QueryOrder? previous;
            private readonly int depth;
            internal readonly EnumerableQuery Source;
            internal QueryOrder(QuerySequence level, QueryOrder? previous)
            {
                this.level = level;
                this.previous = previous;
                depth = (previous?.depth ?? 0) + 1;
                Source = previous?.Source ?? level.Source;
            }

            private (QueryCallback Key, BoundComparison Comparison, bool Descending)[] Levels(Context ctx)
            {
                var levels = new (QueryCallback, BoundComparison, bool)[depth];
                for (QueryOrder? p = this; p is not null; p = p.previous)
                {
                    var q = p.level;
                    levels[p.depth - 1] = (q.Callback!, new BoundComparison(q.ComparisonType!, q.Comparer, ctx),
                        q.Op.EndsWith("Descending", StringComparison.Ordinal));
                }
                return levels;
            }

            internal object?[] Sort(Context ctx, (int Start, int Count)? window, bool last = false, bool collect = false)
            {
                if (window?.Count == 0)
                    return Array.Empty<object?>();
                object?[] entries = ReadQuerySource(Source, ctx);
                if (window?.Start >= entries.Length)
                    return Array.Empty<object?>();
                if (last && window is { } range)
                    window = (Math.Min(entries.Length, range.Start + range.Count) - 1, 1);
                if (entries.Length <= 1 && collect)
                    return entries;
                var levels = new NeoOrderLevel<object?>[depth];
                int index = 0;
                foreach (var (key, comparison, descending) in Levels(ctx))
                {
                    var keys = new object?[entries.Length];
                    for (int i = 0; i < entries.Length; i++)
                        keys[i] = key.Invoke(ctx, entries[i]);
                    levels[index++] = new NeoOrderLevel<object?>(keys, comparison.Compare, descending,
                        comparison.UsesDefault && TypeBindings.IsValueType(comparison.Default.Type.Head!));
                }
                return NeoEnumerableOrdering.OrderBy(entries, levels,
                    () => "System.Comparison`1[System.Int32]", NeoScriptErrorClassification.IsAuthoredCatchable, window);
            }

            // First and Last scan in source order. Only ties need the next
            // key. Last(predicate) filters in that same order before keying.
            internal bool Extreme(Context ctx, bool last, bool filter, ref PreparedCollectionCallback predicate, out object? result)
            {
                result = null;
                bool found = false;
                var levels = Levels(ctx);
                var keys = new object?[levels.Length];
                var cursor = new CollectionCursor(new EnumerableQuery(RuntimeCollection(Source.Source, ctx), Source.ElementType), ctx);
                try
                {
                    while (cursor.MoveNextUnresolved())
                    {
                        object? entry = cursor.ResolveEntry(ctx);
                        if (filter && !predicate.Test(in cursor, entry))
                            continue;
                        int i = 0, order = 0;
                        if (found)
                        {
                            for (; i < levels.Length; i++)
                            {
                                var (key, comparison, descending) = levels[i];
                                object? next = key.Invoke(ctx, entry);
                                // Single-level scans reverse the test, while
                                // chained comparisons swap their operands.
                                bool reverseTest = descending && levels.Length == 1 && !filter;
                                order = descending && !reverseTest ? comparison.Compare(keys[i], next) : comparison.Compare(next, keys[i]);
                                if (reverseTest)
                                    order = -Math.Sign(order);
                                if (order == 0)
                                    continue;
                                if (last ? order > 0 : order < 0)
                                    keys[i] = next;
                                i++;
                                break;
                            }
                            if (last ? order < 0 : order >= 0)
                                continue;
                        }
                        found = true;
                        result = entry;
                        for (; i < levels.Length; i++)
                            keys[i] = levels[i].Key.Invoke(ctx, entry);
                    }
                    return found;
                }
                catch (Exception error) when (cursor.CaptureFailure(error)) { throw; }
                finally { cursor.Dispose(); }
            }
        }

        private sealed class QueryCursor : ScriptCursor, IEqualityComparer<object?>
        {
            private QuerySequence query;
            private object? input;
            private object? inner;
            private bool second;
            private bool skipping = true;
            private int remaining;
            private object?[]? buffer;
            private int index;
            private NeoHashTable<object?, object?>? distinct;
            private Context? equalityContext;
            private BoundEquality? equality;

            // Distinct retains entries, while the active evaluator may change between moves.
            bool IEqualityComparer<object?>.Equals(object? left, object? right) => equality!.Equals(left, right);
            int IEqualityComparer<object?>.GetHashCode(object? value) => equality!.GetHashCode(value);

            internal QueryCursor(QuerySequence query) : base(query.Owner, query.ElementType)
            {
                this.query = query;
                remaining = query.Window?.Count ?? query.Count;
                if (query.Order is null)
                    index = query.Window?.Start ?? 0;
            }

            protected override bool Advance(Context ctx, out object? value)
            {
                try
                {
                    if (Next(ctx, out value))
                        return true;
                }
                catch (Exception error)
                {
                    if (NeoScriptErrorClassification.IsAuthoredCatchable(error))
                        Close(ctx);
                    throw;
                }
                Close(ctx);
                return false;
            }

            private bool Next(Context ctx, out object? value)
            {
                value = null;
                if (query.Order is { } order)
                {
                    buffer ??= order.Sort(ctx, query.Window);
                    if (index == buffer.Length)
                        return false;
                    value = buffer[index++];
                    return true;
                }
                if ((query.Op == "Take" || query.Window.HasValue) && remaining == 0)
                    return false;
                if (query.Op == "Reverse")
                {
                    if (buffer is null)
                    {
                        buffer = ReadQuerySource(query.Source, ctx);
                        index = buffer.Length;
                    }
                    if (index == 0)
                        return false;
                    value = buffer[--index];
                    return true;
                }
                if (query.Op == "Distinct" && !ReferenceEquals(equalityContext, ctx))
                {
                    equality = new BoundEquality(query.ComparisonType ?? RuntimeTypeOf(ElementType), query.Comparer, ctx);
                    equalityContext = ctx;
                }
                if (input is null)
                {
                    input = OpenQuerySource(query.Source, ctx);
                    if (query.Op == "Zip")
                        inner = OpenQuerySource(query.Other!, ctx);
                    if (query.Op == "Distinct")
                        distinct = new NeoHashTable<object?, object?>(
                            this,
                            NeoHashTableKind.Set, 0);
                }
                while (true)
                {
                    if (query.Op == "SelectMany" && inner is not null)
                    {
                        if (AdvanceSequenceCursor(inner, ctx))
                        {
                            value = ReadSequenceCurrent(inner, ctx);
                            return true;
                        }
                        Finish(ref inner, ctx);
                    }
                    if (!AdvanceSequenceCursor(input, ctx))
                    {
                        if (query.Op != "Concat" || second)
                            return false;
                        Finish(ref input, ctx);
                        second = true;
                        input = OpenQuerySource(query.Other!, ctx);
                        continue;
                    }
                    if (query.Window.HasValue)
                    {
                        if (index-- > 0)
                            continue;
                        remaining--;
                        value = query.Callback!.Invoke(ctx, ReadSequenceCurrent(input, ctx));
                        return true;
                    }
                    if (query.Op == "Skip" && remaining > 0)
                    {
                        remaining--;
                        continue;
                    }
                    if (query.Op == "Zip" && !AdvanceSequenceCursor(inner, ctx))
                        return false;
                    value = ReadSequenceCurrent(input, ctx);
                    switch (query.Op)
                    {
                        case "Where":
                            if (!query.Callback!.Test(ctx, value))
                                continue;
                            break;
                        case "Select":
                            value = query.Callback!.Invoke(ctx, value);
                            break;
                        case "SelectMany":
                            inner = OpenQuerySource(QueryEnumerable(query.Callback!.Invoke(ctx, value), ctx), ctx);
                            continue;
                        case "Zip":
                            value = query.Callback!.Invoke(ctx, value, ReadSequenceCurrent(inner, ctx), true);
                            break;
                        case "Distinct":
                            if (!distinct!.Add(value, value, NeoInsertBehavior.None))
                                continue;
                            break;
                        case "SkipWhile":
                            if (skipping && query.Callback!.Test(ctx, value))
                                continue;
                            skipping = false;
                            break;
                        case "TakeWhile":
                            if (!query.Callback!.Test(ctx, value))
                                return false;
                            break;
                        case "Take":
                            remaining--;
                            break;
                        case "Skip":
                        case "Concat":
                            break;
                        default:
                            throw new NSGetterRuntimeError($"Unknown lazy query '{query.Op}'.");
                    }
                    return true;
                }
            }

            private static void Finish(ref object? cursor, Context ctx)
            {
                object? closing = cursor;
                cursor = null;
                if (closing is not null)
                    DisposeSequenceCursor(closing, ctx);
            }

            protected override void Close(Context ctx)
            {
                try
                {
                    Finish(ref inner, ctx);
                }
                finally { Finish(ref input, ctx); }
            }

            protected override void Release()
            {
                (inner as ScriptCursor)?.Abandon();
                (input as ScriptCursor)?.Abandon();
                input = inner = null;
                query = null!;
                buffer = null;
                distinct = null;
                equalityContext = null;
                equality = null;
            }
        }

        private static object?[] ReadQuerySource(EnumerableQuery source, Context ctx)
        {
            var entries = new List<object?>();
            var cursor = OpenQuerySource(source, ctx);
            bool cleanup = true;
            try
            {
                while (AdvanceSequenceCursor(cursor, ctx))
                    entries.Add(ReadSequenceCurrent(cursor, ctx));
                return entries.ToArray();
            }
            catch (Exception error)
            {
                cleanup = NeoScriptErrorClassification.IsAuthoredCatchable(error);
                throw;
            }
            finally
            {
                if (cleanup)
                    DisposeSequenceCursor(cursor, ctx);
                else if (cursor is ScriptCursor script)
                    script.Abandon();
            }
        }
    }
}
