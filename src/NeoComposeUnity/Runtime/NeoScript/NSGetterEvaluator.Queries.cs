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

        // A chain of three or more parts exposes a cheap count when every
        // appended part is a concrete collection or a direct list slice.
        private static bool HasCollectionParts(QuerySequence query)
        {
            static bool CollectionPart(object? source) => source is object?[] or RuntimeSet
                or QuerySequence { Window: { Count: 0 } }
                or QuerySequence { Window: not null, Order: null, Source: { Source: object?[] } };
            while (true)
            {
                if (!CollectionPart(query.Other!.Source))
                    return false;
                if (query.Source.Source is not QuerySequence { Op: "Concat" } left)
                    return CollectionPart(query.Source.Source);
                query = left;
            }
        }

        // Count and default Contains on SelectMany consume nested sequences
        // directly, preserving terminal shortcuts such as skipping a sort.
        private static bool VisitNestedQueries(QuerySequence query, Context ctx, Func<EnumerableQuery, bool> visit)
        {
            var cursor = new CollectionCursor(query.Source, ctx);
            try
            {
                while (cursor.MoveNextUnresolved())
                {
                    var part = QueryEnumerable(query.Callback!.Invoke(ctx, cursor.ResolveEntry(ctx)), ctx);
                    int depth = ctx.NestedQueryDepth;
                    if (part.Source is QuerySequence nested)
                        ctx.NestedQueryDepth = CheckedQueryDepth(depth + nested.Depth);
                    try
                    {
                        if (visit(part))
                            return true;
                    }
                    finally
                    {
                        ctx.NestedQueryDepth = depth;
                    }
                }
                return false;
            }
            catch (Exception error) when (cursor.CaptureFailure(error))
            {
                throw;
            }
            finally
            {
                cursor.Dispose();
            }
        }

        // The visitor closes over its arguments, so it has its own method: a
        // closure in QuerySize or QueryContains would allocate on every call.
        private static int NestedQuerySize(QuerySequence query, Context ctx)
        {
            int total = 0;
            VisitNestedQueries(query, ctx, part =>
            {
                total = NeoInt32.Add(total, QuerySize(part, false, ctx)!.Value, true);
                return false;
            });
            return total;
        }

        private static bool NestedQueryContains(QuerySequence query, object? target, FunctionCollectionContainsInfo info,
            BoundEquality? equality, Context ctx) =>
            VisitNestedQueries(query, ctx, part => QueryContains(part, target, info, equality, ctx));

        // Count evaluates projections, Any may use a cheap length. Neither
        // requires a sort to compute the size of an ordered window.
        private static int? QuerySize(EnumerableQuery input, bool cheap, Context ctx)
        {
            var previous = ctx.client.ActiveSequenceOwners;
            try
            {
                if (input.Source is RuntimeSet set)
                    return set.Count;
                if (input.Source is ScriptSequence script)
                    RequireSequenceClient(script.Owner, ctx);
                else if (input.Source is object?[] list && RuntimeCollection(list, ctx) is object?[] items)
                    return items.Length;
                if (input.Source is QuerySequence q)
                {
                    using var depthScope = new QueryDepthScope(ctx, q);
                    q.Dependencies?.Enter(ctx.client);
                    if (q.Window?.Count == 0)
                        return 0;
                    if (!cheap && q.Op == "SelectMany")
                        return NestedQuerySize(q, ctx);
                    if (q.Op == "Concat")
                    {
                        // Count appended iterators newest first, then use cheap sizes on the original pair.
                        if (q.Source.Source is QuerySequence { Op: "Concat" })
                        {
                            if (cheap && !HasCollectionParts(q))
                                return null;
                            return NeoInt32.Add(QuerySize(q.Other!, false, ctx)!.Value, QuerySize(q.Source, false, ctx)!.Value, true);
                        }
                        // Concat asks each child for a non-enumerating count first.
                        if ((QuerySize(q.Source, true, ctx) ?? (cheap ? null : QuerySize(q.Source, false, ctx))) is not int left)
                            return null;
                        return (QuerySize(q.Other!, true, ctx) ?? (cheap ? null : QuerySize(q.Other!, false, ctx))) is int right
                            ? NeoInt32.Add(left, right, true)
                            : null;
                    }
                    if (q.Order is not null || q.Op == "Reverse"
                        || (q.Window is { } slice && (q.Source.Source is object?[] || (!cheap && slice.Start + slice.Count == int.MaxValue)))
                        || (cheap && q.Op == "Select"))
                    {
                        if (QuerySize(q.Order?.Source ?? q.Source, cheap, ctx) is not int size)
                            return null;
                        if (q.Window is { } window)
                            return Math.Max(0, Math.Min(size - window.Start, window.Count));
                        return size;
                    }
                    // A filter over a list counts off the snapshot its source
                    // cursor would take. AcquireSequenceCursor reads the class
                    // id first and hands a class row to its own enumerator.
                    if (!cheap
                        && q is { Op: "Where", Window: null, Order: null, Dependencies: null }
                        && q.Source.Source is object?[] source
                        && RuntimeCollection(source, ctx) is object?[] entries
                        && FindRowClassIdByReference(entries, ctx) is null)
                        return CountListMatches(q, entries, ctx);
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
                catch (Exception error) when (cursor.CaptureFailure(error))
                {
                    throw;
                }
                finally
                {
                    cursor.Dispose();
                }
            }
            finally
            {
                ctx.client.ActiveSequenceOwners = previous;
            }
        }

        // A spare snapshot for CountListMatches. A nested count takes a new one.
        // It keeps its last list's node, so a disposed client drops it.
        [ThreadStatic]
        private static CollectionSnapshot? spareCountSnapshot;

        /// <summary>
        /// What a QueryCursor over <paramref name="where"/> does when counted,
        /// without its two cursors: the ScriptCollectionCursor's snapshot and
        /// slot selection, each entry read, and the predicate, in that order.
        /// The query has no dependencies, so the cursors would enter none.
        /// </summary>
        private static int CountListMatches(QuerySequence where, object?[] list, Context ctx)
        {
            CollectionSnapshot snapshot = spareCountSnapshot ?? new CollectionSnapshot();
            spareCountSnapshot = null;
            try
            {
                snapshot.Take(list, ctx);
                TypeInfo? slotTarget = SlotSelection(FindRowReference(list, ctx), ctx, out LookupMember? slotLookup);
                int count = 0;
                for (int index = 0; ; index++)
                {
                    // Each advance checks the query's client, as MoveNext does.
                    RequireSequenceClient(where.Owner, ctx);
                    // As the cursor does: a predicate that changed the list fails the count.
                    if (!snapshot.MoveNext(ref index))
                        return count;
                    object? entry = slotTarget is not null && snapshot.Raw(index) is string id
                        ? SlotReferenceOf(id, slotLookup!, slotTarget)
                        : snapshot.Resolve(index, ctx);
                    if (where.Callback!.Test(ctx, entry))
                        count++;
                }
            }
            finally
            {
                snapshot.Clear();
                // It keeps its last list's node and rows, which a disposed client leaves nowhere.
                if (!ctx.client.IsDisposed)
                    spareCountSnapshot = snapshot;
            }
        }

        /// <summary>
        /// Contains over a <c>queryEnumerable</c> conversion, evaluated as
        /// <see cref="EvalSequenceConversion"/> and <see cref="ContainsCore"/>
        /// would. QueryContains only reads the wrapper and never hands it to
        /// a script value, so the site lends its own; a reentrant call through
        /// the same site finds it lent and makes a new one.
        /// </summary>
        private static bool ContainsInConversion(SequenceConversionPointer conversion, FunctionCollectionContainsInfo info,
            NeoScriptScope scope, Context ctx)
        {
            object? source = EvalPointer(conversion.pointer, scope, ctx);
            TypeInfo elementType = CloseContextType(conversion.elementType, ctx);
            object? target = CollectionSearchTarget(EvalPointer(info.valuePointer, scope, ctx), info);
            EnumerableQuery input = LendQuery(conversion, source, elementType);
            try
            {
                return QueryContains(input, target, info, null, ctx);
            }
            finally
            {
                ReturnQuery(conversion, input);
            }
        }

        /// <summary>
        /// Whether <paramref name="pointer"/> is a <c>queryEnumerable</c>
        /// conversion whose wrapper an operator may borrow: one that reads it
        /// before returning and passes it to no script value.
        /// </summary>
        private static bool IsLendableQuery(Pointer pointer, out SequenceConversionPointer conversion)
        {
            if (pointer is SequenceConversionPointer { operation: "queryEnumerable", optional: false, source: null } found)
            {
                conversion = found;
                return true;
            }
            conversion = null!;
            return false;
        }

        /// <summary>
        /// The receiver an operator that borrows its query evaluates, as
        /// <see cref="EvalSequenceConversion"/> and <see cref="ListQueryReceiver"/>
        /// would build it. The caller hands it to <see cref="ReturnQuery"/> in a finally.
        /// </summary>
        private static EnumerableQuery EvalLentQuery(SequenceConversionPointer conversion, NeoScriptScope scope, Context ctx)
        {
            object? source = EvalPointer(conversion.pointer, scope, ctx);
            return LendQuery(conversion, source, CloseContextType(conversion.elementType, ctx));
        }

        /// <summary>
        /// The site's wrapper, filled, or a new one while a reentrant call
        /// through the same site holds it.
        /// </summary>
        private static EnumerableQuery LendQuery(SequenceConversionPointer conversion, object? source, TypeInfo elementType)
        {
            if (conversion.scratchQueryInUse)
                return new EnumerableQuery(source, elementType);
            var input = conversion.scratchQuery as EnumerableQuery;
            if (input is null)
            {
                input = new EnumerableQuery(source, elementType);
                conversion.scratchQuery = input;
            }
            else
            {
                input.Source = source;
                input.ElementType = elementType;
            }
            conversion.scratchQueryInUse = true;
            return input;
        }

        private static void ReturnQuery(SequenceConversionPointer conversion, EnumerableQuery input)
        {
            if (!ReferenceEquals(input, conversion.scratchQuery))
                return;
            // Keep no collection alive through the site.
            input.Source = null;
            conversion.scratchQueryInUse = false;
        }

        // Default membership ignores order and duplicate occurrences. Do
        // not bypass an ordered window or a user-defined equality comparer.
        private static bool QueryContains(EnumerableQuery input, object? target, FunctionCollectionContainsInfo info,
            BoundEquality? equality, Context ctx)
        {
            var previous = ctx.client.ActiveSequenceOwners;
            try
            {
                if (input.Source is QuerySequence { Window: null } q)
                {
                    RequireSequenceClient(q.Owner, ctx);
                    using var depthScope = new QueryDepthScope(ctx, q);
                    q.Dependencies?.Enter(ctx.client);
                    if (q.Op == "SelectMany")
                        return NestedQueryContains(q, target, info, equality, ctx);
                    if (q.Op == "Concat")
                    {
                        // Probe appended parts newest first, then the original pair in order.
                        if (q.Source.Source is QuerySequence { Op: "Concat" })
                            return QueryContains(q.Other!, target, info, equality, ctx) || QueryContains(q.Source, target, info, equality, ctx);
                        return QueryContains(q.Source, target, info, equality, ctx) || QueryContains(q.Other!, target, info, equality, ctx);
                    }
                    if (q.Order is not null || q.Op == "Reverse" || (q.Op == "Distinct" && q.Comparer is null))
                        return QueryContains(q.Order?.Source ?? q.Source, target, info, equality, ctx);
                }
                if (input.Source is RuntimeSet set)
                    return set.Contains(RuntimeSetKey(target, set, ctx));
                if (input.Source is object?[] list)
                {
                    var collection = RuntimeCollection(list, ctx);
                    if (equality is not null && TryStoredSetContains(collection, target, equality, ctx, out bool contains))
                        return contains;
                    if (equality is null && StoredSetEntryMember(collection, ctx) is { } member)
                        return SetHoldsKey(collection, target, member, ctx);
                }
                if (equality is not null)
                    return EqualityIndexOf(input, target, equality, false, ctx) >= 0;
                if (info.reference && target is not null)
                    return ReferenceIndexOf(input, target, ctx) >= 0;
                return ContainsEntry(input, target, ValueIdOf(target, ctx), info.@decimal, ctx);
            }
            finally
            {
                ctx.client.ActiveSequenceOwners = previous;
            }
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
                    using var depthScope = new QueryDepthScope(ctx, q);
                    q.Dependencies?.Enter(ctx.client);
                    if (q.Order is { } order)
                    {
                        if (q.Window is { } range && (last || range.Start != 0 || range.Count == 0))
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
                    if (q.Op == "Concat")
                        return QueryEndpoint(last ? q.Other! : q.Source, last, ctx, out result)
                            || QueryEndpoint(last ? q.Source : q.Other!, last, ctx, out result);
                    if (!last && q.Op == "Distinct")
                        return QueryEndpoint(q.Source, false, ctx, out result);
                    if (q.Window is { } window)
                    {
                        if (window.Count == 0)
                            return false;
                        if (!last)
                            return TryQueryAt(q.Source, window.Start, ctx, out result);
                        if (QuerySize(q.Source, true, ctx) is int size)
                        {
                            if (window.Start >= size)
                                return false;
                            int end = window.Start + window.Count;
                            if (end < size)
                                return TryQueryAt(q.Source, end - 1, ctx, out result);
                            return QueryEndpoint(q.Source, true, ctx, out result);
                        }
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
                    // Scan consecutive list filters backwards, but test predicates in declaration order.
                    if (last && q.Op == "Where")
                    {
                        var filters = new List<QueryCallback> { q.Callback! };
                        var source = q.Source;
                        while (source.Source is QuerySequence { Op: "Where" } filter)
                        {
                            RequireSequenceClient(filter.Owner, ctx);
                            filter.Dependencies?.Enter(ctx.client);
                            filters.Add(filter.Callback!);
                            source = filter.Source;
                        }
                        if (source.Source is object?[])
                        {
                            var snapshot = new CollectionSnapshot();
                            snapshot.Take(RuntimeCollection(source.Source, ctx), ctx);
                            try
                            {
                                for (int i = snapshot.Count - 1; i >= 0; i--)
                                {
                                    object? entry = snapshot.Resolve(i, ctx);
                                    int j = filters.Count - 1;
                                    while (j >= 0 && filters[j].Test(ctx, entry))
                                        j--;
                                    if (j >= 0)
                                    {
                                        snapshot.CheckVersion();
                                        continue;
                                    }
                                    result = entry;
                                    return true;
                                }
                                return false;
                            }
                            finally
                            {
                                snapshot.Clear();
                            }
                        }
                    }
                }
                var cursor = new CollectionCursor(input, ctx);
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
                catch (Exception error) when (cursor.CaptureFailure(error))
                {
                    throw;
                }
                finally
                {
                    cursor.Dispose();
                }
            }
            finally
            {
                ctx.client.ActiveSequenceOwners = previous;
            }
        }

        private static object? ElementAt(object? collection, int index, Context ctx)
        {
            if (TryQueryAt(collection, index, ctx, out object? item))
                return item;
            throw new NSGetterRuntimeError("Specified argument was out of the range of valid values. (Parameter 'index')", NeoErrorContract.NeoArgumentOutOfRangeError);
        }

        private static bool TryQueryAt(object? collection, int index, Context ctx, out object? result)
        {
            result = null;
            if (index < 0)
                return false;
            var previous = ctx.client.ActiveSequenceOwners;
            try
            {
                if (collection is EnumerableQuery { Source: QuerySequence q } source)
                {
                    RequireSequenceClient(q.Owner, ctx);
                    using var depthScope = new QueryDepthScope(ctx, q);
                    q.Dependencies?.Enter(ctx.client);
                    if (q.Order is { } order)
                    {
                        var (start, count) = q.Window ?? (0, int.MaxValue);
                        if (index >= count)
                            return false;
                        if (start + index == 0)
                            return QueryEndpoint(source, false, ctx, out result);
                        var window = order.Sort(ctx, (start + index, 1));
                        if (window.Length == 0)
                            return false;
                        result = window[0];
                        return true;
                    }
                    if (q.Op == "Select")
                    {
                        if (!TryQueryAt(q.Source, index, ctx, out object? item))
                            return false;
                        result = q.Callback!.Invoke(ctx, item);
                        return true;
                    }
                    if (q.Window is { } slice)
                        return index < slice.Count && TryQueryAt(q.Source, index + slice.Start, ctx, out result);
                    if (index == 0 && q.Op == "Distinct")
                        return QueryEndpoint(q.Source, false, ctx, out result);
                    if (q.Op == "Concat")
                        return TryConcatAt(q, ref index, ctx, out result);
                }
                return ScanAt(collection, ref index, ctx, out result);
            }
            finally
            {
                ctx.client.ActiveSequenceOwners = previous;
            }
        }

        // Repeated Concat calls append parts. An explicit right-hand query
        // stays a single part, even when it is another concatenation.
        private static bool TryConcatAt(QuerySequence chain, ref int index, Context ctx, out object? result)
        {
            var previous = ctx.client.ActiveSequenceOwners;
            try
            {
                RequireSequenceClient(chain.Owner, ctx);
                chain.Dependencies?.Enter(ctx.client);
                bool found = chain.Source.Source is QuerySequence { Op: "Concat" } left
                    ? TryConcatAt(left, ref index, ctx, out result)
                    : TryPartAt(chain.Source, ref index, ctx, out result);
                return found || TryPartAt(chain.Other!, ref index, ctx, out result);
            }
            finally
            {
                ctx.client.ActiveSequenceOwners = previous;
            }
        }

        private static bool TryPartAt(EnumerableQuery part, ref int index, Context ctx, out object? result)
        {
            if (QuerySize(part, true, ctx) is not int length)
                return ScanAt(part, ref index, ctx, out result);
            if (index < length)
                return TryQueryAt(part, index, ctx, out result);
            index -= length;
            result = null;
            return false;
        }

        private static bool ScanAt(object? collection, ref int index, Context ctx, out object? result)
        {
            result = null;
            var cursor = new CollectionCursor(collection, ctx);
            try
            {
                while (cursor.MoveNextUnresolved())
                {
                    if (index-- != 0)
                        continue;
                    result = cursor.ResolveEntry(ctx);
                    return true;
                }
                return false;
            }
            catch (Exception error) when (cursor.CaptureFailure(error))
            {
                throw;
            }
            finally
            {
                cursor.Dispose();
            }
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
            // Whether the body may read __root__ or __context__ by name.
            private readonly bool bindsFrame;

            internal QueryCallback(FunctionWithReturnType body, NeoScriptScope parent, Context ctx)
            {
                this.body = body;
                receiver = ClosureThis(ctx);
                dynamicRoot = NeoScriptValueMarshaller.IsContextRoot(ctx.rootValue);
                root = dynamicRoot ? null : ctx.rootValue;
                typeArguments = ctx.functionTypeArguments is { } args ? (TypeInfo[])args.Clone() : null;
                var layout = body.scopeLayout ??= new NeoScriptScopeLayout(body);
                // A body that captures nothing would get an empty scope of its own.
                if (layout.SharedQueryScope is { } shared)
                {
                    scope = shared;
                    return;
                }
                var bindings = layout.CaptureQuery(body.instructions, parent);
                bindsFrame = layout.QueryReadsFrame;
                bindings.Remove("__context__");
                bindings.Remove("__root__");
                // The pairs, not Values: the value view is its own allocation.
                foreach (KeyValuePair<string, object?> pair in bindings)
                    if (pair.Value is object?[] list)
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
                    if (bindsFrame)
                    {
                        scope["__context__"] = ctx.contextValue;
                        scope["__root__"] = ctx.rootValue;
                    }
                    var callback = new PreparedCollectionCallback(body, scope, ctx, true, CollectionCallbackReturnContract.Projection);
                    try
                    {
                        object? value = pair ? callback.ProjectPair(entry, second) : callback.Project(default, entry);
                        callback.CompleteOperator(value);
                        return value;
                    }
                    catch (Exception error) when (ctx.trace.Attach(error))
                    {
                        throw;
                    }
                    finally
                    {
                        callback.Dispose();
                    }
                }
                finally
                {
                    if (bindsFrame)
                    {
                        scope.Remove("__context__");
                        scope.Remove("__root__");
                    }
                    ctx.BindRoot(previousRoot);
                    ctx.ExitFunction(frame);
                }
            }

            internal bool Test(Context ctx, object? entry) =>
                Invoke(ctx, entry) is bool result ? result : throw new NSGetterRuntimeError("Collection predicate must return bool.");
        }

        // SelectMany discovers additional query chains only when its callback runs.
        private static int CheckedQueryDepth(int depth)
        {
            if (depth > 64)
                throw new NSGetterRuntimeError("NeoScript query depth exceeded 64 operators.");
            return depth;
        }

        // Charge the outer chain once, including operators skipped by terminal shortcuts.
        private readonly struct QueryDepthScope : IDisposable
        {
            private readonly Context context;
            private readonly int previous;

            internal QueryDepthScope(Context ctx, QuerySequence query)
            {
                context = ctx;
                previous = ctx.NestedQueryDepth;
                if (previous == 0)
                    ctx.NestedQueryDepth = query.Depth;
            }

            public void Dispose() => context.NestedQueryDepth = previous;
        }

        private sealed class QuerySequence : ScriptSequence
        {
            // Cursor operations nest on the host stack, as do terminal shortcuts.
            internal readonly int Depth;
            internal readonly string Op;
            private readonly bool sliceBeforeProjection;
            internal readonly EnumerableQuery Source;
            internal readonly EnumerableQuery? Other;
            internal readonly int Count;
            internal readonly QueryCallback? Callback;
            internal readonly TypeBinding? ComparisonType;
            internal readonly object? Comparer;
            internal readonly QueryOrder? Order;
            internal readonly (int Start, int Count)? Window;

            internal QuerySequence(string op, object? collection, TypeInfo element, FunctionWithReturnType? callback,
                NeoScriptScope scope, Context ctx, FunctionCollectionQueryInfo? info = null, int? sliceCount = null)
                : base(ctx.client, CloseContextType(element, ctx))
            {
                Op = op;
                Source = HoldQuerySource(collection, ctx);
                // LINQ moves slices before a projection only for certain iterators.
                sliceBeforeProjection = op == "Select"
                    ? Source.Source is object?[] or QuerySequence { sliceBeforeProjection: true }
                    : op is "Skip" or "Take" or "Reverse" or "Concat" or "Distinct" or "SelectMany";
                if (info?.countPointer is { } count)
                    Count = sliceCount ?? Math.Max(0, NeoInt32.Wrap(Number(EvalPointer(count, scope, ctx)!)));
                if (info?.otherPointer is { } other)
                    Other = HoldQuerySource(EvalPointer(other, scope, ctx), ctx);
                Depth = CheckedQueryDepth(1 + Math.Max((Source.Source as QuerySequence)?.Depth ?? 0, (Other?.Source as QuerySequence)?.Depth ?? 0));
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
                    sliceBeforeProjection = true;
                }
                else if (op is "Skip" or "Take" && Source.Source is QuerySequence { Op: "Select", sliceBeforeProjection: true } projection)
                {
                    // Slice before projecting. Reuse the captured callback and the
                    // evaluated count, including through multiple Select calls.
                    Op = projection.Op;
                    Callback = projection.Callback;
                    var typeInfo = projection.Source.ElementType;
                    var slice = new QuerySequence(op, projection.Source, typeInfo, null, scope, ctx, info, Count);
                    Source = new EnumerableQuery(slice, typeInfo);
                }
                else if (op is "Skip" or "Take")
                {
                    var prior = Source.Source as QuerySequence;
                    Order = prior?.Order;
                    if (prior?.Window is not null || prior?.Order is not null)
                        Source = prior.Source;
                    var (start, length) = prior?.Window ?? (0, int.MaxValue);
                    int amount = Math.Min(Count, length);
                    Window = op == "Skip" ? (start + amount, length - amount) : (start, amount);
                }
                // A statically empty window stays empty through projections and filters.
                // A list with zero entries, however, may grow before traversal.
                if (Order is null && Other is null && Source.Source is QuerySequence { Window: { Count: 0 } } empty)
                    Window = empty.Window;
                if ((op is "ThenBy" or "ThenByDescending" or "Skip" or "Take") && collection is EnumerableQuery { Source: QuerySequence { Dependencies: { } dependencies } })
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
                {
                    int end = range.Start + range.Count;
                    if (end >= entries.Length)
                    {
                        PreparedCollectionCallback unused = default;
                        Extreme(ctx, true, false, ref unused, out object? item, entries);
                        return new[] { item };
                    }
                    window = (end - 1, 1);
                }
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
            internal bool Extreme(Context ctx, bool last, bool filter, ref PreparedCollectionCallback predicate, out object? result, object?[]? entries = null)
            {
                result = null;
                bool found = false;
                var levels = Levels(ctx);
                var keys = new object?[levels.Length];
                // A buffered string is already resolved, even when it resembles a row id.
                object source = entries is null ? Source : KeepDerived(entries, null, values: true);
                var cursor = new CollectionCursor(source, ctx);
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
                catch (Exception error) when (cursor.CaptureFailure(error))
                {
                    throw;
                }
                finally
                {
                    cursor.Dispose();
                }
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
                remaining = query.Window?.Count ?? 0;
                if (query.Order is null)
                    index = query.Window?.Start ?? 0;
            }

            protected override bool Advance(Context ctx, out object? value)
            {
                using var depthScope = new QueryDepthScope(ctx, query);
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
                if (query.Window.HasValue && remaining == 0)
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
                        int depth = ctx.NestedQueryDepth;
                        if (inner is QueryCursor nested)
                            ctx.NestedQueryDepth = CheckedQueryDepth(depth + nested.query.Depth);
                        try
                        {
                            if (AdvanceSequenceCursor(inner, ctx))
                            {
                                value = ReadSequenceCurrent(inner, ctx);
                                return true;
                            }
                        }
                        finally
                        {
                            ctx.NestedQueryDepth = depth;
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
                    if (query.Window.HasValue && index > 0)
                    {
                        index--;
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
                        case "Skip":
                            remaining--;
                            break;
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
                finally
                {
                    Finish(ref input, ctx);
                }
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
            // Materializing a singleton ordered input needs no keys, even
            // when Reverse or a subsequent sort requested the buffer.
            if (source.Source is QuerySequence { Order: { } order, Window: null } q)
            {
                RequireSequenceClient(q.Owner, ctx);
                var previous = ctx.client.ActiveSequenceOwners;
                try
                {
                    using var depthScope = new QueryDepthScope(ctx, q);
                    q.Dependencies?.Enter(ctx.client);
                    return order.Sort(ctx, null, collect: true);
                }
                finally
                {
                    ctx.client.ActiveSequenceOwners = previous;
                }
            }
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
