// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.U2D;
using UnityEngine.Tilemaps;

namespace NeoCompose.Runtime
{
    public sealed partial class NeoTileGridRenderer
    {
        // A half-cell offset places each sprite at its owner's NE corner. The
        // four logical cells touching it own one quarter of its area apiece.
        private readonly struct Corner
        {
            private readonly TileBase? sw, se, nw, ne;
            internal readonly int Mask;
            internal bool HasOwner => sw is not null;

            internal Corner(Dictionary<Vector2Int, TileBase> cells, Vector2Int cell)
            {
                cells.TryGetValue(cell, out sw);
                cells.TryGetValue(cell + Vector2Int.right, out se);
                cells.TryGetValue(cell + Vector2Int.up, out nw);
                cells.TryGetValue(cell + Vector2Int.one, out ne);
                Mask = (sw is null ? 0 : 1) | (se is null ? 0 : 2)
                    | (nw is null ? 0 : 4) | (ne is null ? 0 : 8);
            }

            // Extend the nearest sample across a cut, preferring horizontal
            // neighbors on a tie. These samples never become placements.
            internal TileBase Source => (sw ?? se ?? nw ?? ne)!;

            internal RuleTile.TilingRule? Match(NeoRuleTile tile)
            {
                foreach (var rule in tile.m_TilingRules)
                {
                    int i = 0;
                    for (; i < rule.m_Neighbors.Count; i++)
                    {
                        var p = rule.m_NeighborPositions[i];
                        var other = (p.x + 2 * p.y) switch
                        {
                            1 => se ?? sw ?? ne ?? nw,
                            2 => nw ?? ne ?? sw ?? se,
                            3 => ne ?? nw ?? se ?? sw,
                            _ => Source
                        };
                        if (!tile.RuleMatch(rule.m_Neighbors[i], other!))
                            break;
                    }
                    if (i == rule.m_Neighbors.Count)
                        return rule;
                }
                return null;
            }
        }

        // Ordinary offsets and conventional eight-neighbor rules keep Unity's
        // native behavior. Only the fixed four-corner stencil needs a perimeter.
        private static bool UsesCornerRules(NeoRuleTile tile)
        {
            int directions = 0;
            bool Check(List<RuleTile.TilingRule> rules)
            {
                foreach (var rule in rules)
                {
                    if (rule.m_RuleTransform != RuleTile.TilingRuleOutput.Transform.Fixed)
                        return false;
                    foreach (var p in rule.m_NeighborPositions)
                    {
                        if ((uint)p.x > 1 || (uint)p.y > 1 || p.z != 0 || p == Vector3Int.zero)
                            return false;
                        directions |= 1 << (p.x + p.y * 2);
                    }
                }
                return true;
            }

            if (!Check(tile.m_TilingRules))
                return false;
            foreach (var group in tile.AdditionalOrders)
                if (!Check(group.Rules))
                    return false;
            return (directions & 14) == 14;
        }

        private sealed class CornerCache
        {
            internal readonly Dictionary<(NeoRuleTile, RuleTile.TilingRule?, int), NeoRuleTile> Tiles = new();
            private readonly Dictionary<(Sprite, int), Sprite> sprites = new();

            // Reuse the original texture, pivot and UV mapping. Disconnected
            // quadrants (diagonals and holes) cannot be cut with a rectangle.
            internal Sprite Clip(Sprite source, int mask)
            {
                if (source == null)
                    return source!;
                if (sprites.TryGetValue((source, mask), out var cached))
                    return cached;
                var sprite = Instantiate(source);
                var half = source.rect.size * 0.5f;
                var vertices = new NativeArray<Vector3>(9, Allocator.Temp);
                for (int i = 0; i < 9; i++)
                    vertices[i] = (new Vector2(i % 3 * half.x, i / 3 * half.y) - source.pivot) / source.pixelsPerUnit;
                int count = 0;
                for (int i = 0; i < 4; i++)
                    count += (mask >> i) & 1;
                var triangles = new NativeArray<ushort>(count * 6, Allocator.Temp);
                int t = 0;
                for (int i = 0; i < 4; i++)
                {
                    if ((mask & (1 << i)) == 0)
                        continue;
                    ushort start = (ushort)(i + i / 2);
                    triangles[t++] = start;
                    triangles[t++] = (ushort)(start + 3);
                    triangles[t++] = (ushort)(start + 1);
                    triangles[t++] = (ushort)(start + 1);
                    triangles[t++] = (ushort)(start + 3);
                    triangles[t++] = (ushort)(start + 4);
                }
                sprite.SetVertexCount(vertices.Length);
                sprite.SetVertexAttribute(VertexAttribute.Position, vertices);
                sprite.SetIndices(triangles);
                vertices.Dispose();
                triangles.Dispose();
                sprites.Add((source, mask), sprite);
                return sprite;
            }

            internal void Release()
            {
                foreach (var sprite in sprites.Values)
                {
                    if (Application.isPlaying)
                        Destroy(sprite);
                    else
                        DestroyImmediate(sprite);
                }
            }
        }

        private CornerCache? corners;

        private bool IsCornerTile(TileBase source) =>
            source is NeoRuleTile rule && (tileClasses[source].CornerRules ??= UsesCornerRules(rule));

        private TileBase? ResolveCorner(in Corner corner, int order)
        {
            var primary = corner.Source;
            var source = order == 0 ? primary : OrderedTile(primary, order);
            if (corner.Mask == 15 || !IsCornerTile(primary))
                return corner.HasOwner ? source : null;
            var tile = (NeoRuleTile)source;
            var rule = corner.Match(tile);
            if (rule == null && tile.m_DefaultSprite == null && !corner.HasOwner)
                return null;
            var key = (tile, rule, corner.Mask);
            var cache = corners ??= new CornerCache();
            if (cache.Tiles.TryGetValue(key, out var found))
                return found;

            // The chosen rule has no remaining dependencies. Preserve Unity's
            // random selection and animation, clipping each candidate once.
            var result = ScriptableObject.CreateInstance<NeoRuleTile>();
            result.Configure(SmartTileMatcher);
            result.m_DefaultColliderType = corner.HasOwner ? tile.m_DefaultColliderType : Tile.ColliderType.None;
            if (rule == null)
                result.m_DefaultSprite = tile.m_DefaultSprite == null ? null : cache.Clip(tile.m_DefaultSprite, corner.Mask);
            else
            {
                var copy = rule.Clone();
                copy.m_Neighbors.Clear();
                copy.m_NeighborPositions.Clear();
                if (!corner.HasOwner)
                    copy.m_ColliderType = Tile.ColliderType.None;
                for (int i = 0; i < copy.m_Sprites.Length; i++)
                    copy.m_Sprites[i] = cache.Clip(copy.m_Sprites[i], corner.Mask);
                result.m_TilingRules.Add(copy);
            }
            result.UpdateNeighborPositions();
            tileClasses[result] = tileClasses[source];
            transientTileBases.Add(result);
            cache.Tiles.Add(key, result);
            return result;
        }

        // Only ownerless corners need a separate, collider-free target. Never
        // put them on the provider's map: HasTile is used to bake navigation.
        private static Tilemap Fringe(TileLayerTargetRegistration layer, Tilemap map)
        {
            var maps = layer.FringeMaps ??= new();
            if (!maps.TryGetValue(map, out var result))
            {
                int order = map.GetComponent<TilemapRenderer>().sortingOrder;
                result = CreateVisualMap(map, "Smart tile perimeter", order);
                ShareChunkCulling(layer, result);
                maps.Add(map, result);
            }
            return result;
        }

        // Each absent SW owner is emitted once, by the first real cell in
        // SE, NW, NE order. Never scan the bounding box of a sparse layer.
        private static void CollectFringe(Dictionary<Vector2Int, TileBase> cells, Vector2Int cell, List<Vector2Int> fringe)
        {
            var left = cell + Vector2Int.left;
            var below = cell + Vector2Int.down;
            bool noLeft = !cells.ContainsKey(left);
            bool noBelow = !cells.ContainsKey(below);
            if (noLeft)
                fringe.Add(left);
            if (noBelow && !cells.ContainsKey(below + Vector2Int.right))
                fringe.Add(below);
            if (noLeft && noBelow && !cells.ContainsKey(cell - Vector2Int.one))
                fringe.Add(cell - Vector2Int.one);
        }

        // Yield empty fringe candidates too so async rendering can check its
        // time budget and cancellation even on sparse orders.
        private IEnumerable<(Tilemap map, Vector2Int cell, TileBase? tile)> CornerTiles(
            TileLayerTargetRegistration layer, Dictionary<Vector2Int, TileBase> cells)
        {
            var fringe = new List<Vector2Int>();
            foreach (var entry in cells)
            {
                if (!layer.UsesCorners)
                {
                    yield return (layer.Target.Tilemap, entry.Key, entry.Value);
                    continue;
                }
                CollectFringe(cells, entry.Key, fringe);
                yield return (layer.Target.Tilemap, entry.Key, ResolveCorner(new Corner(cells, entry.Key), 0)!);
            }
            foreach (var cell in fringe)
            {
                var tile = ResolveCorner(new Corner(cells, cell), 0);
                yield return (tile is null ? layer.Target.Tilemap : Fringe(layer, layer.Target.Tilemap), cell, tile);
            }
            if (layer.AdditionalMaps == null)
                yield break;
            foreach (var pair in layer.AdditionalMaps)
            {
                foreach (var entry in cells)
                {
                    var tile = layer.UsesCorners ? ResolveCorner(new Corner(cells, entry.Key), pair.Key)! : OrderedTile(entry.Value, pair.Key);
                    yield return (pair.Value, entry.Key, tile);
                }
                foreach (var cell in fringe)
                {
                    var tile = ResolveCorner(new Corner(cells, cell), pair.Key);
                    yield return (tile is null ? pair.Value : Fringe(layer, pair.Value), cell, tile);
                }
            }
        }

        private void RefreshCorners(TileLayerTargetRegistration layer, Dictionary<Vector2Int, TileBase> cells, Vector2Int changed, TileBase? previous, TileBase? next)
        {
            bool occupancyChanged = (previous is null) != (next is null);
            for (int i = 0; i < 4; i++)
            {
                var cell = changed - new Vector2Int(i % 2, i / 2);
                var corner = new Corner(cells, cell);
                Update(layer.Target.Tilemap, 0);
                if (layer.AdditionalMaps != null)
                    foreach (var pair in layer.AdditionalMaps)
                        Update(pair.Value, pair.Key);

                void Update(Tilemap map, int order)
                {
                    var pos = (Vector3Int)cell;
                    if (i != 0 && !occupancyChanged && corner.Mask == 15)
                    {
                        map.RefreshTile(pos);
                        return;
                    }

                    bool moved = i == 0 && occupancyChanged;
                    var tile = corner.Mask == 0 ? null : ResolveCorner(corner, order);
                    if (corner.HasOwner || moved)
                    {
                        var primary = corner.HasOwner ? tile : null;
                        if (layer.HasOtherRules)
                            map.SetTile(pos, primary);
                        else
                            SmartTileMatcher.SetCorner(map, pos, primary);
                    }
                    if (corner.HasOwner && !moved)
                        return;
                    if (!corner.HasOwner && tile is not null)
                        SmartTileMatcher.SetCorner(Fringe(layer, map), pos, tile);
                    else if (layer.FringeMaps != null && layer.FringeMaps.TryGetValue(map, out var old))
                        SmartTileMatcher.SetCorner(old, pos, null);
                }
            }

            // A plain Tile won't notify conventional rules outside the four
            // corners when added or removed on a mixed layer.
            if (layer.HasOtherRules)
                RefreshIfSmartTileChanged(layer.Target.Tilemap, (Vector3Int)changed, previous, next);
        }
    }
}
