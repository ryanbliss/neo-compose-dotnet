// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable

using System;
using System.Collections.Generic;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json;
using UnityEngine;

namespace NeoCompose.Runtime
{
    // Each uniform block is one palette index. The first partial edit pays
    // for a dense block. Recoloring a whole block never expands it.
    [JsonObject(MemberSerialization.OptIn)]
    internal sealed class NeoTileState
    {
        internal const int Side = 16;
        [JsonProperty] internal List<string> Palette = new();
        [JsonProperty] internal Block[] Blocks = Array.Empty<Block>();
        // Only authored shadows carry an origin. Runtime-created rows own their
        // Cell and remain ordinary Save roots. Session masks are never serialized.
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] internal int[]? Origin;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] internal Dictionary<int, double>? PlacedAt;
        internal HashSet<int>? SessionCells;

        internal double? Stamp(int key) => PlacedAt != null && PlacedAt.TryGetValue(key, out var time) ? time : null;
        internal void SetStamp(int key, double? time)
        {
            if (time.HasValue)
                (PlacedAt ??= new())[key] = time.Value;
            else
                PlacedAt?.Remove(key);
        }
        private HashSet<int>? writable;
        internal struct Block
        {
            public int color;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public int[]? pixels;
        }

        internal NeoTileState Copy() => new NeoTileState
        {
            Origin = Origin,
            PlacedAt = PlacedAt == null ? null : new Dictionary<int, double>(PlacedAt),
            SessionCells = SessionCells == null ? null : new HashSet<int>(SessionCells),
            Palette = new List<string>(Palette),
            Blocks = (Block[])Blocks.Clone()
        };

        internal static NeoTileState Create(int width, int height, string type) => new NeoTileState
        {
            Palette = new List<string> { type },
            Blocks = new Block[Columns(width) * Columns(height)]
        };
        internal static int Columns(int n) => (n + Side - 1) / Side;
        internal static int Index(int x, int y, int width) => y / Side * Columns(width) + x / Side;
        private static int Pixel(int x, int y) => (y % Side) * Side + (x % Side);

        internal string Read(int x, int y, int width)
        {
            ref var block = ref Blocks[Index(x, y, width)];
            return Palette[block.pixels is null ? block.color : block.pixels[Pixel(x, y)]];
        }

        internal int Count(int width, int height)
        {
            if (!Palette.Contains(string.Empty))
                return width * height;
            int count = 0;
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    if (Read(x, y, width).Length > 0)
                        count++;
            return count;
        }

        internal int Color(string type)
        {
            int code = Palette.IndexOf(type);
            if (code >= 0)
                return code;
            Palette.Add(type);
            return Palette.Count - 1;
        }
        internal void Set(int x, int y, int width, int color)
        {
            int i = Index(x, y, width);
            ref var block = ref Blocks[i];
            if ((writable ??= new()).Add(i) || block.pixels == null)
            {
                if (block.pixels == null)
                {
                    block.pixels = new int[Side * Side];
                    Array.Fill(block.pixels, block.color);
                }
                else
                    block.pixels = (int[])block.pixels.Clone();
            }
            block.pixels[Pixel(x, y)] = color;
        }

        internal int Recolor(int width, int height, Predicate<string> matches, string target, Vector2Int origin, List<Vector2Int> delta)
        {
            int code = Color(target);
            int changed = 0;
            int columns = Columns(width);
            var eligible = new bool[Palette.Count];
            for (int i = 0; i < eligible.Length; i++)
                eligible[i] = matches(Palette[i]);
            for (int i = 0; i < Blocks.Length; i++)
            {
                int x = i % columns * Side, y = i / columns * Side;
                int w = Math.Min(Side, width - x), h = Math.Min(Side, height - y);
                ref var block = ref Blocks[i];
                if (block.pixels == null)
                {
                    if (eligible[block.color])
                    {
                        block.color = code;
                        if (delta.Capacity < delta.Count + w * h)
                            delta.Capacity = Math.Max(delta.Capacity * 2, delta.Count + width * height);
                        for (int dy = 0; dy < h; dy++)
                            for (int dx = 0; dx < w; dx++)
                                delta.Add(origin + new Vector2Int(x + dx, y + dy));
                        changed += w * h;
                    }
                    continue;
                }
                int same = 0;
                for (int dy = 0; dy < h; dy++)
                    for (int dx = 0; dx < w; dx++)
                    {
                        int before = block.pixels![dy * Side + dx];
                        if (eligible[before])
                        {
                            Set(x + dx, y + dy, width, code);
                            delta.Add(origin + new Vector2Int(x + dx, y + dy));
                            changed++;
                        }
                        if (before == code || eligible[before])
                            same++;
                    }
                if (same == w * h)
                    block = new Block { color = code };
            }
            return changed;
        }
    }

    internal sealed class NeoTileRange
    {
        internal readonly NeoTilePlacementRecord Anchor;
        internal ObjectMemberValue Row;
        internal readonly Vector2Int Local;
        internal readonly int Width, Height;
        internal NeoTileState State;

        // Only cells exposed through a value query need a generated view.
        // Allocate the projection cache one touched 16x16 block at a time.
        private NeoTilePlacementRecord?[][]? views;
        internal ref NeoTilePlacementRecord? ViewSlot(Vector2Int cell)
        {
            var p = cell - Anchor.Cell;
            views ??= new NeoTilePlacementRecord?[State.Blocks.Length][];
            var block = views[NeoTileState.Index(p.x, p.y, Width)] ??= new NeoTilePlacementRecord?[NeoTileState.Side * NeoTileState.Side];
            return ref block[p.y % NeoTileState.Side * NeoTileState.Side + p.x % NeoTileState.Side];
        }
        internal NeoTileRange(NeoTilePlacementRecord anchor, ObjectMemberValue row, Vector2Int local)
        {
            Anchor = anchor;
            Row = row;
            Local = local;
            if (row.tileSize is not { Length: 2 } size || size[0] <= 0 || size[1] <= 0 || (long)size[0] * size[1] > 65536)
                throw new InvalidOperationException($"Invalid tile extent on '{row.id}'.");
            Width = size[0];
            Height = size[1];
            var end = new Vector2Int(Width - 1, Height - 1);
            NeoReadOnlyTileGridPrimitive.CheckedPlacementCell(anchor.Cell, end);
            NeoReadOnlyTileGridPrimitive.CheckedPlacementCell(local, end);
            State = row.tileState ?? NeoTileState.Create(Width, Height, anchor.AssetClassId);
            if (State.Blocks.Length != NeoTileState.Columns(Width) * NeoTileState.Columns(Height) || State.Palette.Count == 0)
                throw new InvalidOperationException($"Invalid tile blocks on '{row.id}'.");
        }
        internal string TypeAt(Vector2Int cell)
        {
            var p = cell - Anchor.Cell;
            return (uint)p.x < (uint)Width && (uint)p.y < (uint)Height ? State.Read(p.x, p.y, Width) : string.Empty;
        }
        internal string Id(Vector2Int cell) => CellId(Anchor.SourceTileLayerLinkId, Local + (cell - Anchor.Cell));
        internal static string CellId(string link, Vector2Int p) => NeoClient.VirtualValueId(link, FormattableString.Invariant($"cell:{p.x}:{p.y}"));
        internal IEnumerable<Vector2Int> Cells()
        {
            for (int y = 0; y < Height; y++)
                for (int x = 0; x < Width; x++)
                    if (State.Read(x, y, Width).Length != 0)
                        yield return Anchor.Cell + new Vector2Int(x, y);
        }
    }

    public partial class NeoClient
    {
        // Only queries that expose a tile as a value need generated rows.
        // These aliases never become list members, physical assets or save roots.
        internal NeoTilePlacementRecord TileView(NeoTileRange range, Vector2Int cell)
        {
            var anchor = range.Anchor;
            var p = range.Local + (cell - anchor.Cell);
            ref var slot = ref range.ViewSlot(cell);
            string id = slot?.PlacementValueId ?? range.Id(cell);
            var found = VirtualRow(id, out var live) ? (live as ObjectMemberValue)?.tileView : null;
            var type = range.TypeAt(cell);
            var delta = cell - anchor.Cell;
            var stamp = range.State.PlacedAt?.GetValueOrDefault(delta.y * range.Width + delta.x, anchor.UpdatedAtMs) ?? anchor.UpdatedAtMs;
            if (found != null && found.Cell == cell && found.AssetClassId == type && found.UpdatedAtMs == stamp && found.Ownership == anchor.Ownership)
            {
                found.ViewRange = range;
                return slot = found;
            }
            string cid = found?.CellValueId ?? VirtualValueId(id, "Cell");
            var record = new NeoTilePlacementRecord(id, id, cell, type, anchor.Ownership, anchor.Order, anchor.SourceTileLayerLinkId, anchor.SourceObjectInstanceId, stamp, cid);
            record.ViewRange = range;
            if (found != null && found.AssetClassId != type && (nodesByValueId.ContainsKey(id) || generatedValuesByValueId.ContainsKey(id)))
                DisposeWrappersTouchingRows(new[] { id });
            if (type.Length == 0)
                return record;
            var vector = new Vector2MemberValue { id = cid, value = new NeoVector2Value { x = p.x, y = p.y }, mapKey = range.Row.mapKey };
            var tile = new ObjectMemberValue
            {
                id = id,
                classId = type,
                tileView = record,
                mapKey = range.Row.mapKey,
                containerId = range.Row.containerId,
                value = new Dictionary<string, string> { { "Cell", cid } }
            };
            var ownership = anchor.Ownership ?? (TryGetValueOwnership(range.Row.id, out var current) ? current : NeoValueOwnership.Asset);
            SetVirtualValue(cid, vector, ownership);
            SetVirtualValue(id, tile, ownership);
            SyncVirtualValueNode(cid, vector, ownership);
            SyncVirtualValueNode(id, tile, ownership);
            return slot = record;
        }

        internal bool TryTileAddress(string id, out (NeoTileRange range, Vector2Int cell) address)
        {
            address = default;
            if (!VirtualRow(id, out var live) || live is not ObjectMemberValue { tileView: { ViewRange: { } old } view })
                return false;
            if (ResolveValueRow(old.Row.id) is not ObjectMemberValue { tileSize: not null } row || row.IsRemoved)
                return false;
            if (!ReferenceEquals(old.Row, row))
                view.ViewRange = new NeoTileRange(old.Anchor, row, old.Local);
            address = (view.ViewRange, view.Cell);
            return true;
        }

        // The physical row is a compression unit, not the identity of a
        // saved edit. Remap only when the source layout actually changed.
        private bool RebaseTileEdits(string? partition)
        {
            List<ObjectMemberValue>? stale = null;
            Vector2Int Origin(ObjectMemberValue row)
            {
                if (row.value?.TryGetValue("Cell", out var id) == true &&
                    data.values.TryGetValue(id, out var child) && child is Vector2MemberValue { value: { } point })
                    return new Vector2Int((int)point.x, (int)point.y);
                return Vector2Int.zero;
            }
            foreach (var item in saveData.values.Values)
            {
                if (item is not ObjectMemberValue { tileSize: { Length: 2 } size, tileState: { Origin: { Length: 2 } p } } row || row.containerId == null)
                    continue;
                if (partition == null ? row.mapKey != null && !data.values.ContainsKey(row.containerId) && !data.values.ContainsKey(row.id) : row.mapKey != partition)
                    continue;
                if (data.values.GetValueOrDefault(row.id) is ObjectMemberValue { tileSize: { Length: 2 } next } current &&
                    current.containerId == row.containerId && current.classId == row.classId &&
                    size[0] == next[0] && size[1] == next[1] && Origin(current) == new Vector2Int(p[0], p[1]) &&
                    current.value?.GetValueOrDefault("Cell") == row.value?.GetValueOrDefault("Cell"))
                    continue;
                (stale ??= new()).Add(row);
            }
            if (stale == null)
                return false;
            var changes = new Dictionary<string, Dictionary<Vector2Int, (string type, double? stamp)>>();
            foreach (var old in stale)
            {
                var state = old.tileState!;
                var start = state.Origin!;
                var size = old.tileSize!;
                if (size[0] <= 0 || size[1] <= 0 || (long)size[0] * size[1] > 65536)
                    throw new InvalidOperationException("Invalid saved tile extent.");
                if (!changes.TryGetValue(old.containerId!, out var cells))
                    changes[old.containerId!] = cells = new();
                for (int y = 0; y < size[1]; y++)
                    for (int x = 0; x < size[0]; x++)
                    {
                        var type = state.Read(x, y, size[0]);
                        var stamp = state.Stamp(y * size[0] + x);
                        if (type != old.classId || stamp.HasValue)
                            cells[new Vector2Int(start[0] + x, start[1] + y)] = (type, stamp);
                    }
            }
            var replacements = new List<ObjectMemberValue>();
            foreach (var item in data.values.Values)
            {
                if (item is not ObjectMemberValue { tileSize: { Length: 2 } size, containerId: { } list } row ||
                    !changes.TryGetValue(list, out var cells) || cells.Count == 0)
                    continue;
                var origin = Origin(row);
                ObjectMemberValue? copy = null;
                if (size[0] <= 0 || size[1] <= 0 || (long)size[0] * size[1] > 65536)
                    throw new InvalidOperationException("Invalid authored tile extent.");
                for (int y = 0; y < size[1]; y++)
                    for (int x = 0; x < size[0]; x++)
                    {
                        if (!cells.TryGetValue(origin + new Vector2Int(x, y), out var edit) || (edit.type == row.classId && edit.stamp == null))
                            continue;
                        if (copy == null)
                        {
                            copy = (ObjectMemberValue)CloneRowForWrite(row);
                            copy.tileState = NeoTileState.Create(size[0], size[1], row.classId!);
                            copy.tileState.Origin = new[] { origin.x, origin.y };
                            replacements.Add(copy);
                        }
                        copy.tileState!.Set(x, y, size[0], copy.tileState.Color(edit.type));
                        copy.tileState.SetStamp(y * size[0] + x, edit.stamp);
                    }
            }
            foreach (var old in stale)
            {
                saveData.values.Remove(old.id);
                pendingSaveRows?.Remove(old.id);
            }
            foreach (var row in replacements)
                saveData.values[row.id] = row;
            return true;
        }

        internal NeoTileState? WritableTileSource(NeoValueOwnership ownership, NeoTileRange range)
        {
            if (ownership != NeoValueOwnership.Save || !sessionData.values.ContainsKey(range.Row.id))
                return range.State;
            if (!TryGetWritableShadowSource(ownership, range.Row.id, out ObjectMemberValue? row))
                return null;
            return row.tileState ?? NeoTileState.Create(range.Width, range.Height, row.classId!);
        }

        private void StampTileOrigin(NeoTileRange range, NeoTileState state)
        {
            if (state.Origin == null && data.values.ContainsKey(range.Row.id))
                state.Origin = new[] { range.Local.x, range.Local.y };
        }

        private NeoTileState EditTileRange(NeoWritePlan plan, NeoValueOwnership ownership, NeoTileRange range)
        {
            var row = range.Row;
            if (plan.Rows.TryGetValue((ownership, row.id), out var staged) && staged is ObjectMemberValue { tileState: { } existing })
                return existing;
            var next = (ObjectMemberValue)CloneRowForWrite(row);
            next.tileSize = row.tileSize;
            next.tileState = WritableTileSource(ownership, range)?.Copy() ?? throw new NeoPlacementValidationException("tile-grid-placement-row-missing", "Cannot persist a Session-only tile.");
            StampTileOrigin(range, next.tileState);
            plan.Set(ownership, next);
            return next.tileState;
        }
        internal bool StageClearRange(NeoWritePlan plan, NeoValueOwnership ownership, NeoTileRange range)
        {
            if (WritableTileSource(ownership, range) == null)
                return true;
            if (!data.values.ContainsKey(range.Row.id))
                return false;
            var state = EditTileRange(plan, ownership, range);
            var empty = state.Color(string.Empty);
            Array.Fill(state.Blocks, new NeoTileState.Block { color = empty });
            if (ownership == NeoValueOwnership.Session)
            {
                var mask = state.SessionCells ??= new();
                for (int i = 0; i < range.Width * range.Height; i++)
                    mask.Add(i);
            }
            else if (range.State.SessionCells is { } mask)
            {
                var visible = EditTileRange(plan, NeoValueOwnership.Session, range);
                int color = visible.Color(string.Empty);
                for (int i = 0; i < range.Width * range.Height; i++)
                    if (!mask.Contains(i))
                        visible.Set(i % range.Width, i / range.Width, range.Width, color);
            }
            return true;
        }
        internal bool StageTileCell(NeoWritePlan plan, NeoValueOwnership ownership, string id, string? type)
        {
            if (!TryTileAddress(id, out var address))
                return false;
            return StageTileCell(plan, ownership, address.range, address.cell, type);
        }
        internal bool StageTileCell(NeoWritePlan plan, NeoValueOwnership ownership, NeoTileRange range, Vector2Int cell, string? type, bool placed = false)
        {
            var p = cell - range.Anchor.Cell;
            var physical = range.Row.id;
            var reset = type == null;
            var key = p.y * range.Width + p.x;
            double? restoredStamp = null;
            if (type == null)
            {
                var fallback = ownership == NeoValueOwnership.Session && saveData.values.TryGetValue(physical, out var saved) ? saved : data.values.GetValueOrDefault(physical);
                if (fallback is not ObjectMemberValue original)
                {
                    if (range.Width == 1 && range.Height == 1)
                    {
                        plan.Remove(ownership, physical);
                        if (range.Anchor.CellValueId is { } cid && HasWritableValue(ownership, cid))
                            plan.Remove(ownership, cid);
                        return true;
                    }
                    type = string.Empty;
                }
                else
                {
                    type = original.tileState?.Read(p.x, p.y, range.Width) ?? original.classId;
                    restoredStamp = original.tileState?.Stamp(key);
                }
            }
            var state = EditTileRange(plan, ownership, range);
            state.Set(p.x, p.y, range.Width, state.Color(type ?? string.Empty));
            if (placed || reset)
                state.SetStamp(key, placed ? NeoTimestamp.Now().EpochMilliseconds : restoredStamp);
            if (ownership == NeoValueOwnership.Session)
            {
                var mask = state.SessionCells ??= new();
                if (reset)
                    mask.Remove(key);
                else
                    mask.Add(key);
                if (mask.Count == 0 && reset)
                    plan.Remove(ownership, physical);
            }
            else if (ownership == NeoValueOwnership.Save && range.State.SessionCells is { } mask && !mask.Contains(key))
            {
                var visible = EditTileRange(plan, NeoValueOwnership.Session, range);
                visible.Set(p.x, p.y, range.Width, visible.Color(type ?? string.Empty));
                visible.SetStamp(key, state.Stamp(key));
            }
            return true;
        }
    }
}

namespace NeoCompose.Runtime
{
    internal sealed partial class NeoTileGridLookupCache
    {
        internal sealed class RangeIndex
        {
            internal readonly List<NeoTileRange> Items = new();
            internal readonly Dictionary<string, NeoTileRange> ById = new();
            private readonly Dictionary<Vector2Int, List<NeoTileRange>> buckets = new();
            internal bool Exclusive = true;
            internal bool CanBatch = true;
            internal List<NeoTilePlacementRecord>? Standalone;
            internal void IncludeStandalone(List<NeoTilePlacementRecord> records)
            {
                CanBatch = Exclusive;
                if (records.Count == 0)
                    return;
                Exclusive = false;
                Standalone = records;
                var seen = new HashSet<Vector2Int>();
                foreach (var record in records)
                {
                    if (!seen.Add(record.Cell))
                        CanBatch = false;
                    if (At(record.Cell) is not { } nearby)
                        continue;
                    foreach (var range in nearby)
                    {
                        var delta = record.Cell - range.Anchor.Cell;
                        if ((uint)delta.x < (uint)range.Width && (uint)delta.y < (uint)range.Height)
                            CanBatch = false;
                    }
                }
            }
            private Dictionary<string, (NeoTileRange range, Vector2Int cell)>? addresses;
            internal bool TryAddress(string id, out (NeoTileRange range, Vector2Int cell) result)
            {
                if (addresses == null)
                {
                    addresses = new();
                    foreach (var range in Items)
                        for (int y = 0; y < range.Height; y++)
                            for (int x = 0; x < range.Width; x++)
                            {
                                var cell = range.Anchor.Cell + new Vector2Int(x, y);
                                addresses[range.Id(cell)] = (range, cell);
                            }
                }
                return addresses.TryGetValue(id, out result);
            }
            private static Vector2Int Bucket(Vector2Int cell) => new Vector2Int(cell.x >> 4, cell.y >> 4);

            internal void Add(NeoTileRange range)
            {
                Items.Add(range);
                if (!ById.TryAdd(range.Row.id, range))
                    Exclusive = false;
                var p = range.Anchor.Cell;
                var first = Bucket(p);
                var last = Bucket(p + new Vector2Int(range.Width - 1, range.Height - 1));
                for (int y = first.y; y <= last.y; y++)
                    for (int x = first.x; x <= last.x; x++)
                    {
                        var key = new Vector2Int(x, y);
                        if (!buckets.TryGetValue(key, out var list))
                            buckets[key] = list = new();
                        foreach (var other in list)
                        {
                            var q = other.Anchor.Cell;
                            if ((long)p.x < (long)q.x + other.Width && (long)q.x < (long)p.x + range.Width &&
                               (long)p.y < (long)q.y + other.Height && (long)q.y < (long)p.y + range.Height)
                                Exclusive = false;
                        }
                        list.Add(range);
                    }
            }
            internal NeoTileRange? SingleAt(Vector2Int cell)
            {
                if (Items.Count == 1)
                    return Items[0].TypeAt(cell).Length == 0 ? null : Items[0];
                if (At(cell) is { } candidates)
                    foreach (var candidate in candidates)
                        if (candidate.TypeAt(cell).Length != 0)
                            return candidate;
                return null;
            }
            internal List<NeoTileRange>? At(Vector2Int cell) => buckets.TryGetValue(Bucket(cell), out var list) ? list : null;
        }

        internal RangeIndex? TileRanges(string layerId) => GetTileLayerIndex(layerId).Ranges;

        internal List<Vector2Int>? RangeCells(string layerId)
        {
            var index = GetTileLayerIndex(layerId);
            if (index.Ranges is not { } ranges)
                return null;
            var cells = new HashSet<Vector2Int>(index.CandidatesByCell.Keys);
            foreach (var range in ranges.Items)
                cells.UnionWith(range.Cells());
            var ordered = new List<Vector2Int>(cells);
            ordered.Sort(static (a, b) => a.y != b.y ? a.y.CompareTo(b.y) : a.x.CompareTo(b.x));
            return ordered;
        }

        private NeoTilePlacementRecord? FindRangeTile(TileLayerIndex index, string id)
        {
            if (index.Ranges is not { } ranges)
                return null;
            var client = primitive.Client;
            if (client.TryTileAddress(id, out var old))
            {
                foreach (var range in ranges.Items)
                {
                    if (range.Anchor.SourceTileLayerLinkId != old.range.Anchor.SourceTileLayerLinkId)
                        continue;
                    var cell = range.Anchor.Cell + (old.range.Local + (old.cell - old.range.Anchor.Cell) - range.Local);
                    if (range.TypeAt(cell).Length != 0)
                        return client.TileView(range, cell);
                }
                return null;
            }
            // Opaque ids from a previous session have no coordinates. Build
            // the inverse index only on demand, without hydrating tile views.
            return ranges.TryAddress(id, out var address) && address.range.TypeAt(address.cell).Length != 0
                ? client.TileView(address.range, address.cell) : null;
        }

        internal NeoTileRange? RenderRange(string layer, Vector2Int cell)
        {
            var index = GetTileLayerIndex(layer);
            if (index.Ranges is { Exclusive: true } single)
                return single.SingleAt(cell);
            if (index.Ranges == null)
                return null;
            var candidates = TileCandidatesAt(layer, cell);
            return candidates.Count == 0 ? null : candidates[candidates.Count - 1].ViewRange;
        }

        private static void RangeDelta(TileLayerIndex before, TileLayerIndex after, List<Vector2Int> clear, List<Vector2Int> refresh)
        {
            if (before.Ranges == null && after.Ranges == null)
                return;
            var prior = new Dictionary<string, NeoTileRange>();
            if (before.Ranges != null)
                foreach (var r in before.Ranges.Items)
                    prior.TryAdd(r.Row.id, r);
            var changed = new HashSet<Vector2Int>(clear);
            changed.UnionWith(refresh);
            clear.Clear();
            refresh.Clear();
            if (after.Ranges != null)
                foreach (var next in after.Ranges.Items)
                {
                    if (!prior.TryGetValue(next.Row.id, out var old) || old.Anchor.Cell != next.Anchor.Cell || old.Width != next.Width || old.Height != next.Height)
                    {
                        changed.UnionWith(next.Cells());
                        continue;
                    }
                    prior.Remove(next.Row.id);
                    if (ReferenceEquals(old.Row, next.Row))
                        continue;
                    int columns = NeoTileState.Columns(next.Width);
                    for (int i = 0; i < next.State.Blocks.Length; i++)
                    {
                        var a = old.State.Blocks[i];
                        var b = next.State.Blocks[i];
                        if (a.pixels == null && b.pixels == null && old.State.Palette[a.color] == next.State.Palette[b.color])
                            continue;
                        int x0 = i % columns * NeoTileState.Side, y0 = i / columns * NeoTileState.Side;
                        for (int y = y0; y < Math.Min(y0 + NeoTileState.Side, next.Height); y++)
                            for (int x = x0; x < Math.Min(x0 + NeoTileState.Side, next.Width); x++)
                                if (old.State.Read(x, y, next.Width) != next.State.Read(x, y, next.Width))
                                    changed.Add(next.Anchor.Cell + new Vector2Int(x, y));
                    }
                }
            foreach (var r in prior.Values)
                changed.UnionWith(r.Cells());
            foreach (var cell in changed)
            {
                bool occupied = after.CandidatesByCell.ContainsKey(cell);
                if (!occupied && after.Ranges?.At(cell) is { } entries)
                    foreach (var r in entries)
                        if (r.TypeAt(cell).Length != 0)
                        {
                            occupied = true;
                            break;
                        }
                (occupied ? refresh : clear).Add(cell);
            }
        }
    }

    public partial class NeoReadOnlyTileGridPrimitive
    {
        private readonly Dictionary<string, NeoGeneratedClassValue> rangeSprites = new();
        internal NeoTileProjection? RenderProjection(string layer, Vector2Int cell, string expected = "")
        {
            var range = LookupCache.RenderRange(layer, cell);
            if (range == null)
                return ResolveTileCached(layer, cell, expected);
            string type = range.TypeAt(cell);
            if (!ClassExtendsClass(type, expected))
                return null;
            if (!rangeSprites.TryGetValue(type, out var tile))
            {
                tile = ResolveGeneratedClassDefault(type);
                if (tile == null)
                    return ResolveTileCached(layer, cell, expected);
                rangeSprites.Add(type, tile);
            }
            var anchor = range.Anchor;
            return new NeoTileProjection(string.Empty, layer, cell, tile, anchor.Order, NeoTileOutputSourceKind.TileLayerLink, anchor.SourceObjectInstanceId, anchor.SourceTileLayerLinkId);
        }
    }
}

namespace NeoCompose.Runtime
{
    // A proof for an isolated class-only write. Extra rows, a rebase or a
    // shadowing store require the normal placement validation and diff.
    internal sealed class NeoTileRecolor
    {
        internal readonly string GridId, LayerId;
        internal readonly List<Vector2Int> Cells = new();
        internal readonly Dictionary<string, ObjectMemberValue> Rows = new();
        internal int Version;
        internal NeoTileRecolor(string grid, string layer)
        {
            GridId = grid;
            LayerId = layer;
        }
        internal bool IsCurrent(NeoWritePlan plan)
        {
            if (plan.Version != Version || plan.Bindings.Count != 0 || plan.Rows.Count != Rows.Count)
                return false;
            foreach (var pair in Rows)
                if (!ReferenceEquals(plan.Resolve(pair.Key), pair.Value))
                    return false;
            return true;
        }
        internal bool Apply(NeoTileGridLookupCache.RangeIndex index)
        {
            foreach (var pair in Rows)
                if (!index.ById.ContainsKey(pair.Key))
                    return false;
            foreach (var pair in Rows)
            {
                var range = index.ById[pair.Key];
                range.Row = pair.Value;
                range.State = pair.Value.tileState!;
            }
            return true;
        }
    }

    public partial class NeoClient
    {
        private int RecolorTiles(NeoWritePlan plan, NeoValueOwnership ownership, NeoReadOnlyTileGridPrimitive grid,
            string layer, NeoTileGridLookupCache.RangeIndex index, string from, string to, Vector2Int center, Vector2Int[]? offsets)
        {
            var edit = new NeoTileRecolor(grid.GridValueId, layer);
            bool Matches(string type) => type.Length != 0 && type != to && ClassExtendsClass(type, from);
            ObjectMemberValue Stage(NeoTileRange range, NeoTileState state)
            {
                var next = (ObjectMemberValue)CloneRowForWrite(range.Row);
                next.tileState = state;
                StampTileOrigin(range, state);
                edit.Rows.Add(next.id, next);
                plan.Set(ownership, next);
                return next;
            }
            int standalone = 0;
            if (index.Standalone is { } singles)
                foreach (var record in singles)
                {
                    if (!Matches(record.AssetClassId))
                        continue;
                    if (offsets != null && Array.IndexOf(offsets, record.Cell - center) < 0)
                        continue;
                    if (StageTileConversion(plan, ownership, record.PlacementValueId, to))
                        standalone++;
                }
            if (offsets == null)
            {
                foreach (var range in index.Items)
                {
                    if (WritableTileSource(ownership, range) is not { } source)
                        continue;
                    var state = source.Copy();
                    if (state.Recolor(range.Width, range.Height, Matches, to, range.Anchor.Cell, edit.Cells) > 0)
                        Stage(range, state);
                }
            }
            else
            {
                foreach (var offset in offsets)
                {
                    var cell = NeoReadOnlyTileGridPrimitive.CheckedPlacementCell(center, offset);
                    if (index.At(cell) is not { } candidates)
                        continue;
                    foreach (var range in candidates)
                    {
                        var p = cell - range.Anchor.Cell;
                        if ((uint)p.x >= (uint)range.Width || (uint)p.y >= (uint)range.Height)
                            continue;
                        edit.Rows.TryGetValue(range.Row.id, out var row);
                        var source = row?.tileState ?? WritableTileSource(ownership, range);
                        if (source == null || !Matches(source.Read(p.x, p.y, range.Width)))
                            break;
                        row ??= Stage(range, source.Copy());
                        var state = row.tileState!;
                        state.Set(p.x, p.y, range.Width, state.Color(to));
                        edit.Cells.Add(cell);
                        break;
                    }
                }
            }
            if (edit.Cells.Count != 0 || standalone != 0)
            {
                if (ownership == NeoValueOwnership.Session || sessionData.values.Count != 0)
                    foreach (var pair in edit.Rows)
                    {
                        var range = index.ById[pair.Key];
                        var state = pair.Value.tileState!;
                        if (ownership == NeoValueOwnership.Session)
                        {
                            var mask = state.SessionCells ??= new();
                            for (int y = 0; y < range.Height; y++)
                                for (int x = 0; x < range.Width; x++)
                                    if (state.Read(x, y, range.Width) != range.State.Read(x, y, range.Width))
                                        mask.Add(y * range.Width + x);
                        }
                        else if (range.State.SessionCells is { } mask)
                        {
                            var visible = (ObjectMemberValue)CloneRowForWrite(range.Row);
                            var merged = visible.tileState = state.Copy();
                            merged.SessionCells = mask;
                            foreach (var position in mask)
                            {
                                int x = position % range.Width, y = position / range.Width;
                                merged.Set(x, y, range.Width, merged.Color(range.State.Read(x, y, range.Width)));
                                merged.SetStamp(position, range.State.Stamp(position));
                            }
                            plan.Set(NeoValueOwnership.Session, visible);
                        }
                    }
                edit.Version = plan.Version;
                if (standalone == 0)
                    plan.Recolor = edit;
                plan.Commit();
            }
            return edit.Cells.Count + standalone;
        }
    }
}
