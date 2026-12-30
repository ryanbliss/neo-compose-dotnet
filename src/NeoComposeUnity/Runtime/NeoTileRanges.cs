// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.
#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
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
            [JsonIgnore] public int[]? pixels;
            // Early builds of schema 49 wrote a JSON index array.
            [JsonProperty("pixels")]
            private int[]? LegacyPixels
            {
                set
                {
                    if (value is not { Length: Side * Side } || Array.Exists(value, i => i < 0))
                        throw new JsonSerializationException("Invalid legacy tile block.");
                    pixels = value;
                }
            }

            // A partial block always has 256 entries. Its byte length therefore
            // encodes the index width without a header. A two-class field needs
            // just 32 bytes per mixed block, instead of 256 JSON integers.
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            private byte[]? packed
            {
                get
                {
                    if (pixels == null)
                        return null;
                    int bits = 1;
                    foreach (int index in pixels)
                        while (bits < 31 && (index >> bits) != 0)
                            bits++;
                    var bytes = new byte[Side * Side / 8 * bits];
                    ulong buffer = 0;
                    int used = 0, offset = 0;
                    foreach (int index in pixels)
                    {
                        buffer |= (ulong)(uint)index << used;
                        used += bits;
                        while (used >= 8)
                        {
                            bytes[offset++] = (byte)buffer;
                            buffer >>= 8;
                            used -= 8;
                        }
                    }
                    return bytes;
                }
                set
                {
                    if (value == null)
                        return;
                    const int plane = Side * Side / 8;
                    int bits = value.Length / plane;
                    if (bits < 1 || bits > 31 || value.Length % plane != 0)
                        throw new JsonSerializationException("Invalid tile palette block size.");
                    pixels = new int[Side * Side];
                    ulong buffer = 0, mask = (1UL << bits) - 1;
                    int used = 0, offset = 0;
                    for (int i = 0; i < pixels.Length; i++)
                    {
                        while (used < bits)
                        {
                            buffer |= (ulong)value[offset++] << used;
                            used += 8;
                        }
                        pixels[i] = (int)(buffer & mask);
                        buffer >>= bits;
                        used -= bits;
                    }
                }
            }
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

        internal bool UniformlyEmpty
        {
            get
            {
                foreach (var block in Blocks)
                    if (block.pixels != null || Palette[block.color].Length != 0)
                        return false;
                return true;
            }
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
                // Most two-class edits collapse a mixed block. Record the
                // delta first and only copy pixels if another class survives.
                int start = delta.Count;
                bool uniform = true;
                for (int dy = 0; dy < h; dy++)
                    for (int dx = 0; dx < w; dx++)
                    {
                        int before = block.pixels![dy * Side + dx];
                        if (eligible[before])
                        {
                            delta.Add(origin + new Vector2Int(x + dx, y + dy));
                            changed++;
                        }
                        else if (before != code)
                            uniform = false;
                    }
                if (uniform)
                    block = new Block { color = code };
                else if (delta.Count > start)
                {
                    block.pixels = (int[])block.pixels!.Clone();
                    for (int k = start; k < delta.Count; k++)
                    {
                        var p = delta[k] - origin;
                        block.pixels[Pixel(p.x, p.y)] = code;
                    }
                }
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
        internal bool Contains(Vector2Int cell) =>
            (uint)(cell.x - Anchor.Cell.x) < (uint)Width && (uint)(cell.y - Anchor.Cell.y) < (uint)Height;

        internal string TypeAt(Vector2Int cell)
        {
            var p = cell - Anchor.Cell;
            return (uint)p.x < (uint)Width && (uint)p.y < (uint)Height ? State.Read(p.x, p.y, Width) : string.Empty;
        }
        internal double StampAt(Vector2Int cell)
        {
            var p = cell - Anchor.Cell;
            return State.PlacedAt?.GetValueOrDefault(p.y * Width + p.x, Anchor.UpdatedAtMs) ?? Anchor.UpdatedAtMs;
        }
        internal string Id(Vector2Int cell) => CellId(Anchor.SourceTileLayerLinkId, Local + (cell - Anchor.Cell));
        internal static string CellId(string link, Vector2Int p) => NeoClient.VirtualValueId(link, string.Concat("cell:", p.x.ToString(System.Globalization.CultureInfo.InvariantCulture), ":", p.y.ToString(System.Globalization.CultureInfo.InvariantCulture)));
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
            ref var slot = ref range.ViewSlot(cell);
            string id = slot?.PlacementValueId ?? range.Id(cell);
            var found = VirtualRow(id, out var live) ? (live as ObjectMemberValue)?.tileView : null;
            var type = range.TypeAt(cell);
            var stamp = range.StampAt(cell);
            if (found != null && found.Cell == cell && found.AssetClassId == type && found.UpdatedAtMs == stamp && found.Ownership == anchor.Ownership)
            {
                found.ViewRange = range;
                return slot = found;
            }
            string? cid = found?.CellValueId;
            var record = new NeoTilePlacementRecord(id, id, cell, type, anchor.Ownership, anchor.Order, anchor.SourceTileLayerLinkId, anchor.SourceObjectInstanceId, stamp, cid);
            record.ViewRange = range;
            if (found != null && found.AssetClassId != type && (nodesByValueId.ContainsKey(id) || generatedValuesByValueId.ContainsKey(id)))
                DisposeWrappersTouchingRows(new[] { id });
            if (type.Length == 0)
                return record;
            var tile = new ObjectMemberValue
            {
                id = id,
                classId = type,
                tileView = record,
                mapKey = range.Row.mapKey,
                containerId = range.Row.containerId
            };
            var ownership = anchor.Ownership ?? (TryGetValueOwnership(range.Row.id, out var current) ? current : NeoValueOwnership.Asset);
            record.PendingCell = this;
            if (cid != null)
                OpenTileCell(tile, record, ownership);
            SetVirtualValue(id, tile, ownership);
            SyncVirtualValueNode(id, tile, ownership);
            return slot = record;
        }

        // Getting a tile, its identity or its class does not read Cell. Keep the
        // vector and child map out of the row index until a field read needs them.
        internal void OpenTileCell(ObjectMemberValue tile, NeoTilePlacementRecord record, NeoValueOwnership? owner = null)
        {
            var range = record.ViewRange!;
            var p = range.Local + (record.Cell - range.Anchor.Cell);
            var cid = record.CellValueId ??= VirtualValueId(tile.id, "Cell");
            var ownership = owner ?? record.Ownership ?? (TryGetValueOwnership(range.Row.id, out var current) ? current : NeoValueOwnership.Asset);
            var vector = new Vector2MemberValue { id = cid, value = new NeoVector2Value { x = p.x, y = p.y }, mapKey = range.Row.mapKey };
            tile.value = new() { { "Cell", cid } };
            record.PendingCell = null;
            SetVirtualValue(cid, vector, ownership);
            SyncVirtualValueNode(cid, vector, ownership);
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

        private static Vector2Int? TileOrigin(IReadOnlyDictionary<string, MemberValue> rows, ObjectMemberValue row)
        {
            if (row.StoredFieldId("Cell", expand: false) is { } id && rows.TryGetValue(id, out var child)
                && child is Vector2MemberValue { value: { } point } && point.x == (int)point.x && point.y == (int)point.y)
                return new Vector2Int((int)point.x, (int)point.y);
            return null;
        }

        internal NeoTileSaveLocation? AuthoredTileLocation(string id) =>
            AuthoredTileLocation(data.values, data.values.GetValueOrDefault(id));

        private NeoTileSaveLocation? AuthoredTileLocation(IReadOnlyDictionary<string, MemberValue> rows, MemberValue? value)
        {
            if (value is ObjectMemberValue { tileSize: null, containerId: { } list, classId: { } type } row &&
                TileOrigin(rows, row) is { } cell && IsTileClass(type))
                return new NeoTileSaveLocation(list, cell);
            return null;
        }

        // A standalone tile may become the anchor of a rectangle, or disappear
        // into a sibling's rectangle. In both cases only its local cell changed.
        private NeoTileSaveLocation? SavedTileLocation(MemberValue item, IReadOnlyDictionary<string, MemberValue> authored)
        {
            authored.TryGetValue(item.id, out var current);
            if (current is ObjectMemberValue { tileSize: null })
            {
                // A standalone placement still follows its id. Refresh its fallback
                // address in case a later export compacts it after a move.
                if (AuthoredTileLocation(authored, current) is { } updated)
                {
                    if (item is ObjectMemberValue converted)
                        converted.tileEdit = updated;
                    else if (item is NullMemberValue removed)
                        removed.tileEdit = updated;
                }
                return null;
            }
            if (item is NullMemberValue { IsRemoved: true } removal)
            {
                if (removal.tileEdit != null)
                    return removal.tileEdit;
                if (current is ObjectMemberValue { containerId: { } owner } anchor && TileOrigin(authored, anchor) is { } origin)
                    return new NeoTileSaveLocation(owner, origin);
                // Markers from older saves carry only the id. The old export
                // is the only way to distinguish retired tiles from other rows.
                return current == null ? SaveOptions.ResolveLegacyTile?.Invoke(item.id) : null;
            }
            if (item is not ObjectMemberValue { containerId: { } list, classId: { } type } row)
                return null;
            if (row.tileEdit is { } previous)
                return TileOrigin(saveData.values, row) is { } moved
                    ? new NeoTileSaveLocation(list, moved) : previous;
            if (row.StoredFieldId("Cell", expand: false) is not { } key ||
                (current == null && saveData.values.ContainsKey(key)) || !TryGetClass(type, out _) || !IsTileClass(type))
                return null; // Runtime placements own their vector and stay standalone.
            if ((TileOrigin(saveData.values, row) ?? TileOrigin(authored, row)) is { } cell)
                return new NeoTileSaveLocation(list, cell);
            var location = SaveOptions.ResolveLegacyTile?.Invoke(item.id);
            if (location == null || location.list != null && location.list != list)
                throw new InvalidOperationException($"Cannot locate saved tile '{row.id}' in Tiles '{list}'. Supply NeoSaveOptions.ResolveLegacyTile from the previous export.");
            return location;
        }

        private bool RebaseTileEdits(string? partition, IReadOnlyDictionary<string, MemberValue> authored)
        {
            HashSet<MemberValue>? stale = null;
            Dictionary<string, Dictionary<Vector2Int, (string type, double? stamp)>>? changes = null;
            void Add(string list, Vector2Int cell, string type, double? stamp)
            {
                changes ??= new();
                if (!changes.TryGetValue(list, out var cells))
                    changes[list] = cells = new();
                if (cells.TryAdd(cell, (type, stamp)) || type.Length == 0)
                    return;
                // A tile may have moved into the space left by a removal.
                // Keep the occupant regardless of save enumeration order.
                if (cells[cell].type.Length != 0)
                    throw new InvalidOperationException($"Conflicting saved tile edits at {cell} in Tiles '{list}'.");
                cells[cell] = (type, stamp);
            }
            Vector2Int Origin(ObjectMemberValue row) => TileOrigin(authored, row) ??
                throw new InvalidOperationException($"Missing authored Cell for tile rectangle '{row.id}'.");
            static void CheckExtent(int[] size)
            {
                if (size[0] <= 0 || size[1] <= 0 || (long)size[0] * size[1] > 65536)
                    throw new InvalidOperationException("Invalid tile extent.");
            }

            foreach (var item in saveData.values.Values)
            {
                if (item is not (ObjectMemberValue { containerId: not null } or NullMemberValue { IsRemoved: true }))
                    continue;
                if (partition == null)
                {
                    if (item.mapKey != null && !authored.ContainsKey(item.id) &&
                        (item.containerId == null || !authored.ContainsKey(item.containerId)))
                        continue;
                }
                else if (item.mapKey != partition && !(item.mapKey == null && item is NullMemberValue))
                    continue;

                if (item is not ObjectMemberValue { tileSize: { } size } row)
                {
                    var address = SavedTileLocation(item, authored);
                    if (address == null)
                        continue;
                    // Old removal markers may not have a map key. Leave them
                    // pending until the corresponding list's partition arrives.
                    if (item.mapKey == null && address.list != null && !authored.ContainsKey(address.list) &&
                        (partition != null || data.valuePartitions.Keys.Any()))
                        continue;
                    if (address.list != null)
                        Add(address.list, new Vector2Int(address.x, address.y), item.IsRemoved ? string.Empty : item.classId!, (item as ObjectMemberValue)?.tilePlacedAt);
                    (stale ??= new()).Add(item);
                    // A moved anchor's saved vector would translate its whole rectangle.
                    if (item is ObjectMemberValue moved && moved.StoredFieldId("Cell") is { } id &&
                        saveData.values.GetValueOrDefault(id) is Vector2MemberValue savedCell)
                        stale.Add(savedCell);
                    continue;
                }
                if (size.Length != 2 || row.tileState?.Origin is not { Length: 2 } p)
                    continue;
                var list = row.containerId!;
                if (authored.GetValueOrDefault(row.id) is ObjectMemberValue { tileSize: { Length: 2 } next } current &&
                    current.containerId == list && current.classId == row.classId &&
                    size[0] == next[0] && size[1] == next[1] && Origin(current) == new Vector2Int(p[0], p[1]) &&
                    current.StoredFieldId("Cell") == row.StoredFieldId("Cell"))
                    continue;
                (stale ??= new()).Add(row);
                CheckExtent(size);
                for (int y = 0; y < size[1]; y++)
                    for (int x = 0; x < size[0]; x++)
                    {
                        var type = row.tileState.Read(x, y, size[0]);
                        var stamp = row.tileState.Stamp(y * size[0] + x);
                        if (type != row.classId || stamp.HasValue)
                            Add(list, new Vector2Int(p[0] + x, p[1] + y), type, stamp);
                    }
            }
            if (stale == null)
                return false;
            var replacements = new List<ObjectMemberValue>();
            if (changes != null)
                foreach (var item in authored.Values)
                {
                    if (item is not ObjectMemberValue { tileSize: { Length: 2 } size, containerId: { } list } row ||
                        !changes.TryGetValue(list, out var cells))
                        continue;
                    var origin = Origin(row);
                    CheckExtent(size);
                    ObjectMemberValue? copy = null;
                    void Apply(int x, int y, (string type, double? stamp) edit)
                    {
                        if (edit.type == row.classId && edit.stamp == null)
                            return;
                        if (copy == null)
                        {
                            copy = (ObjectMemberValue)CloneRowForWrite(row);
                            var existing = saveData.values.GetValueOrDefault(row.id) as ObjectMemberValue;
                            copy.tileState = existing?.tileState is { } state && !stale.Contains(existing)
                                ? state.Copy() : NeoTileState.Create(size[0], size[1], row.classId!);
                            copy.tileState.Origin = new[] { origin.x, origin.y };
                            replacements.Add(copy);
                        }
                        copy.tileState!.Set(x, y, size[0], copy.tileState.Color(edit.type));
                        copy.tileState.SetStamp(y * size[0] + x, edit.stamp);
                    }
                    if (cells.Count < size[0] * size[1])
                    {
                        foreach (var edit in cells)
                        {
                            var offset = edit.Key - origin;
                            if ((uint)offset.x < (uint)size[0] && (uint)offset.y < (uint)size[1])
                                Apply(offset.x, offset.y, edit.Value);
                        }
                    }
                    else
                        for (int y = 0; y < size[1]; y++)
                            for (int x = 0; x < size[0]; x++)
                                if (cells.TryGetValue(origin + new Vector2Int(x, y), out var edit))
                                    Apply(x, y, edit);
                }
            // Known locations outside the new layout were deleted by the author.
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
            // Only competing cells need priority resolution. All other
            // locations on the same layer still use the shared block edit.
            private HashSet<Vector2Int>? conflicts;
            internal bool UniqueRows => Items.Count == ById.Count;
            internal bool Exclusive => CanBatch && Standalone == null;
            internal bool CanBatch => UniqueRows && conflicts is not { Count: > 0 };
            internal bool Contested(Vector2Int cell) => conflicts?.Contains(cell) == true;
            internal List<NeoTilePlacementRecord>? Standalone;
            internal List<Vector2Int>? Ordered;
            private Dictionary<Vector2Int, List<NeoTilePlacementRecord>>? standaloneByCell;
            internal void IncludeStandalone(List<NeoTilePlacementRecord> records, Dictionary<Vector2Int, List<NeoTilePlacementRecord>> candidates)
            {
                if (records.Count == 0)
                    return;
                Standalone = records;
                standaloneByCell = candidates;
                var seen = new HashSet<Vector2Int>();
                foreach (var record in records)
                    if (!seen.Add(record.Cell) || Covers(record.Cell))
                        (conflicts ??= new()).Add(record.Cell);
            }
            private bool Covers(Vector2Int cell)
            {
                if (At(cell) is { } nearby)
                    foreach (var range in nearby)
                        if (range.Contains(cell))
                            return true;
                return false;
            }
            internal void RefreshConflict(Vector2Int cell, int singles)
            {
                Ordered = null;
                if (At(cell) is { } nearby)
                    foreach (var range in nearby)
                        if (range.Contains(cell))
                            singles++;
                if (singles > 1)
                    (conflicts ??= new()).Add(cell);
                else
                    conflicts?.Remove(cell);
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
                ById.TryAdd(range.Row.id, range);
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
                            int left = Math.Max(Math.Max(p.x, q.x), x << 4), bottom = Math.Max(Math.Max(p.y, q.y), y << 4);
                            long right = Math.Min(Math.Min((long)p.x + range.Width, (long)q.x + other.Width), ((long)x + 1) << 4);
                            long top = Math.Min(Math.Min((long)p.y + range.Height, (long)q.y + other.Height), ((long)y + 1) << 4);
                            for (long cy = bottom; cy < top; cy++)
                                for (long cx = left; cx < right; cx++)
                                    (conflicts ??= new()).Add(new Vector2Int((int)cx, (int)cy));
                        }
                        list.Add(range);
                    }
            }
            // Movement changes the world buckets, never link-local identity.
            // Only occupied cells of the old and new footprints need a delta.
            internal void Replace(NeoTileRange before, NeoTileRange after)
            {
                Items[Items.IndexOf(before)] = after;
                ById[before.Row.id] = after;
                addresses = null;
                Ordered = null;
                UpdateBuckets(before, false);
                UpdateBuckets(after, true);
            }

            private void UpdateBuckets(NeoTileRange range, bool add)
            {
                var first = Bucket(range.Anchor.Cell);
                var last = Bucket(range.Anchor.Cell + new Vector2Int(range.Width - 1, range.Height - 1));
                for (int y = first.y; y <= last.y; y++)
                    for (int x = first.x; x <= last.x; x++)
                    {
                        var key = new Vector2Int(x, y);
                        if (add)
                        {
                            if (!buckets.TryGetValue(key, out var list))
                                buckets[key] = list = new();
                            list.Add(range);
                        }
                        else
                        {
                            var list = buckets[key];
                            list.Remove(range);
                            if (list.Count == 0)
                                buckets.Remove(key);
                        }
                    }
            }
            // Match CompareLoserToWinner without opening value rows. The
            // standalone bucket is already sorted. Only equal stamps need ids.
            internal NeoTileRange? WinnerAt(Vector2Int cell, out NeoTilePlacementRecord? single, out string type)
            {
                single = null;
                if (!Contested(cell))
                {
                    var only = SingleAt(cell, out type);
                    if (only != null || standaloneByCell == null)
                        return only;
                }
                if (standaloneByCell != null && standaloneByCell.TryGetValue(cell, out var records) && records.Count > 0)
                    single = records[records.Count - 1];
                type = single?.AssetClassId ?? string.Empty;
                double stamp = single?.UpdatedAtMs ?? double.NegativeInfinity;
                NeoTileRange? best = null;
                if (At(cell) is { } nearby)
                    foreach (var range in nearby)
                    {
                        string candidate = range.TypeAt(cell);
                        if (candidate.Length == 0)
                            continue;
                        double next = range.StampAt(cell);
                        int comparison = next.CompareTo(stamp);
                        if (comparison < 0 || comparison == 0 && string.CompareOrdinal(range.Id(cell), best?.Id(cell) ?? single?.InstanceId) >= 0)
                            continue;
                        best = range;
                        stamp = next;
                        type = candidate;
                        single = null;
                    }
                return best;
            }
            // A link has at most one occupant per cell, independent of sibling priority.
            internal NeoTileRange? OnLink(Vector2Int cell, string sourceLinkId, out NeoTilePlacementRecord? single)
            {
                single = null;
                if (standaloneByCell != null && standaloneByCell.TryGetValue(cell, out var records))
                    foreach (var record in records)
                        if (record.SourceTileLayerLinkId == sourceLinkId)
                        {
                            single = record;
                            return null;
                        }
                if (At(cell) is { } nearby)
                    foreach (var range in nearby)
                        if (range.Anchor.SourceTileLayerLinkId == sourceLinkId && range.TypeAt(cell).Length != 0)
                            return range;
                return null;
            }

            internal NeoTileRange? SingleAt(Vector2Int cell, out string type)
            {
                if (Items.Count == 1)
                {
                    var only = Items[0];
                    type = only.TypeAt(cell);
                    return type.Length == 0 ? null : only;
                }
                if (At(cell) is { } candidates)
                    foreach (var candidate in candidates)
                    {
                        type = candidate.TypeAt(cell);
                        if (type.Length != 0)
                            return candidate;
                    }
                type = string.Empty;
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
            if (ranges.Ordered != null)
                return ranges.Ordered;
            var ordered = new List<Vector2Int>(index.CandidatesByCell.Keys);
            if (ranges.CanBatch)
            {
                int count = ordered.Count;
                foreach (var range in ranges.Items)
                    count += range.State.Count(range.Width, range.Height);
                ordered.Capacity = count;
                foreach (var range in ranges.Items)
                    ordered.AddRange(range.Cells());
            }
            else
            {
                var cells = new HashSet<Vector2Int>(ordered);
                foreach (var range in ranges.Items)
                    cells.UnionWith(range.Cells());
                ordered = new List<Vector2Int>(cells);
            }
            ordered.Sort(static (a, b) => a.y != b.y ? a.y.CompareTo(b.y) : a.x.CompareTo(b.x));
            return ranges.Ordered = ordered;
        }

        private NeoTilePlacementRecord? FindRangeTile(TileLayerIndex index, string id)
        {
            if (index.Ranges is not { } ranges)
                return null;
            var client = primitive.Client;
            if (client.TryTileAddress(id, out var old))
            {
                if (ReferenceEquals(ranges.ById.GetValueOrDefault(old.range.Row.id), old.range) && old.range.TypeAt(old.cell).Length != 0)
                    return client.TileView(old.range, old.cell);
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
            return GetTileLayerIndex(layer).Ranges?.WinnerAt(cell, out _, out _);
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
        internal int Version, StandaloneCount;
        internal int ConsumedRows;
        internal bool MembershipChanged;
        internal NeoTileRecolor(string grid, string layer)
        {
            GridId = grid;
            LayerId = layer;
        }
        internal bool IsCurrent(NeoWritePlan plan)
        {
            if (plan.Version != Version || plan.Bindings.Count != 0 || plan.Rows.Count != Rows.Count + StandaloneCount + ConsumedRows)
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
            if (MembershipChanged)
                index.Ordered = null;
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
            string layer, NeoTileGridLookupCache.RangeIndex index, string from, string to, Vector2Int center, Vector2Int[]? offsets, string? sourceLinkId)
        {
            var edit = new NeoTileRecolor(grid.GridValueId, layer);
            bool Matches(string type) => type.Length != 0 && CanConvertTileClass(type, from, to, ownership);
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
            void ConvertStandalone(NeoTilePlacementRecord record)
            {
                if (!CanConvertPlacement(record, ownership, sourceLinkId) ||
                    !TryGetWritableShadowSource(ownership, record.PlacementValueId, out ObjectMemberValue? row) ||
                    row.classId == null || !Matches(row.classId))
                    return;
                if (StageTileConversion(plan, ownership, record.PlacementValueId, to))
                {
                    standalone++;
                    edit.Cells.Add(record.Cell);
                }
            }
            if (offsets == null)
            {
                if (index.Standalone is { } singles)
                    foreach (var record in singles)
                    {
                        if (sourceLinkId == null && index.Contested(record.Cell))
                        {
                            index.WinnerAt(record.Cell, out var winner, out _);
                            if (!ReferenceEquals(record, winner))
                                continue;
                        }
                        ConvertStandalone(record);
                    }
                foreach (var range in index.Items)
                {
                    if (!CanConvertPlacement(range.Anchor, ownership, sourceLinkId) || WritableTileSource(ownership, range) is not { } source)
                        continue;
                    var state = source.Copy();
                    int start = edit.Cells.Count;
                    if (state.Recolor(range.Width, range.Height, Matches, to, range.Anchor.Cell, edit.Cells) == 0)
                        continue;
                    if (sourceLinkId == null && !index.CanBatch)
                    {
                        // Undo the hidden portion in the staged copy. Compare
                        // against the committed winners until the entire edit
                        // is ready, including the other overlapping ranges.
                        int write = start;
                        for (int i = start; i < edit.Cells.Count; i++)
                        {
                            var cell = edit.Cells[i];
                            if (index.Contested(cell) && !ReferenceEquals(index.WinnerAt(cell, out _, out _), range))
                            {
                                var p = cell - range.Anchor.Cell;
                                state.Set(p.x, p.y, range.Width, state.Color(source.Read(p.x, p.y, range.Width)));
                            }
                            else
                                edit.Cells[write++] = cell;
                        }
                        edit.Cells.RemoveRange(write, edit.Cells.Count - write);
                    }
                    if (edit.Cells.Count > start)
                        Stage(range, state);
                }
            }
            else
            {
                foreach (var offset in offsets)
                {
                    var cell = NeoReadOnlyTileGridPrimitive.CheckedPlacementCell(center, offset);
                    // Resolve through holes before matching the visible class.
                    var range = sourceLinkId == null
                        ? index.WinnerAt(cell, out var single, out _)
                        : index.OnLink(cell, sourceLinkId, out single);
                    if (single != null && !plan.Rows.ContainsKey((ownership, single.PlacementValueId)))
                        ConvertStandalone(single);
                    if (range == null || !CanConvertPlacement(range.Anchor, ownership, sourceLinkId))
                        continue;
                    var p = cell - range.Anchor.Cell;
                    edit.Rows.TryGetValue(range.Row.id, out var row);
                    var source = row?.tileState ?? WritableTileSource(ownership, range);
                    if (source == null || !Matches(source.Read(p.x, p.y, range.Width)))
                        continue;
                    row ??= Stage(range, source.Copy());
                    var state = row.tileState!;
                    state.Set(p.x, p.y, range.Width, state.Color(to));
                    edit.Cells.Add(cell);
                }
            }
            if (edit.Cells.Count != 0)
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
                edit.StandaloneCount = standalone;
                if (edit.Rows.Count != 0)
                    plan.Recolor = edit;
                plan.Commit();
            }
            return edit.Cells.Count;
        }
    }
}
