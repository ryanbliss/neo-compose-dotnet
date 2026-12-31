// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using UnityEngine;

namespace NeoCompose.Runtime
{
    public interface INeoTileGridContent
    {
        NeoReadOnlyTileGridPrimitive Primitive
        {
            get;
        }
        IReadOnlyList<IReadOnlyNeoTileLayerRuntime> TileLayersInOrder
        {
            get;
        }
        IReadOnlyList<IReadOnlyNeoObjectLayerRuntime> ObjectLayersInOrder
        {
            get;
        }
        NeoTileGridRenderer? Renderer
        {
            get;
        }
        IDisposable OnChanged(Action<NeoTileGridChangedArgs> handler);
    }

    public interface INeoWritableTileGridContent : INeoTileGridContent
    {
        new NeoTileGridPrimitive Primitive
        {
            get;
        }
    }

    /// <summary>A snapshot of a visible tile's grid position and generated type.</summary>
    public readonly struct NeoTileCell
    {
        private readonly Type tileType;

        internal NeoTileCell(Vector2Int cell, NeoGeneratedClassValue tile)
        {
            Cell = cell;
            tileType = tile.GetType();
        }

        public Vector2Int Cell
        {
            get;
        }

        /// <summary>Matches generated classes and interfaces, including inherited types.</summary>
        public bool Is<TTile>() where TTile : class, INeoValueReference =>
            typeof(TTile).IsAssignableFrom(tileType);
    }

    public static class NeoTileGridContentLookupExtensions
    {
        /// <summary>Returns the visible tile at a grid cell, or null for an empty cell.
        /// Range tiles can be inspected without opening their individual values.</summary>
        public static NeoTileCell? GetTileCell(this IReadOnlyNeoTileLayerRuntime layer, Vector2Int cell)
        {
            if (layer is null)
                throw new ArgumentNullException(nameof(layer));
            if (layer is NeoGeneratedTileLayerValue generated)
                return generated.BoundPrimitive.GetTileCell(layer.LayerId, cell);
            return layer.GetTile(cell) is { } tile ? new NeoTileCell(cell, tile) : null;
        }

        /// <summary>Snapshots the visible cells of an SDK grid layer in GetTiles order.
        /// Positions include the owning layer link's offset.</summary>
        public static IReadOnlyList<NeoTileCell> GetTileCells(this IReadOnlyNeoTileLayerRuntime layer)
        {
            if (layer is null)
                throw new ArgumentNullException(nameof(layer));
            if (layer is NeoGeneratedTileLayerValue { BoundPrimitive: var grid }
                && grid.VisibleRangeCells(layer.LayerId, out int count) is { } cells)
            {
                var result = new List<NeoTileCell>(count);
                foreach (var cell in cells)
                    if (grid.GetTileCell(layer.LayerId, cell) is { } tile)
                        result.Add(tile);
                return result;
            }

            var winners = NeoWorldLayerRuntimeSupport.GetRenderSnapshot(layer).Winners;
            var snapshot = new NeoTileCell[winners.Count];
            for (int i = 0; i < snapshot.Length; i++)
                snapshot[i] = new NeoTileCell(winners[i].Cell, winners[i].Tile);
            return snapshot;
        }

        public static TTile? GetTile<TTile>(
            this IReadOnlyNeoTileLayerRuntime layer,
            Vector2Int cell)
            where TTile : class, INeoValueReference
        {
            if (layer is null)
                throw new ArgumentNullException(nameof(layer));
            return layer.GetTile(cell) as TTile;
        }

        public static IReadOnlyList<TTile> GetTiles<TTile>(
            this IReadOnlyNeoTileLayerRuntime layer,
            Vector2Int cell)
            where TTile : class, INeoValueReference
        {
            if (layer is null)
                throw new ArgumentNullException(nameof(layer));
            var tile = layer.GetTile(cell) as TTile;
            return tile is null
                ? Array.Empty<TTile>()
                : new[] { tile };
        }

        public static IReadOnlyList<TTile> GetTiles<TTile>(
            this IReadOnlyNeoTileLayerRuntime layer)
            where TTile : class, INeoValueReference
        {
            if (layer is null)
                throw new ArgumentNullException(nameof(layer));
            var typedTiles = new List<TTile>();
            foreach (var tile in layer.GetTiles())
            {
                var typed = tile as TTile;
                if (typed is not null)
                {
                    typedTiles.Add(typed);
                }
            }
            return typedTiles;
        }

        public static TObject? GetObject<TObject>(
            this IReadOnlyNeoObjectLayerRuntime layer,
            Vector2Int cell)
            where TObject : class, INeoValueReference
        {
            if (layer is null)
                throw new ArgumentNullException(nameof(layer));
            return layer.GetObject(cell) as TObject;
        }

        public static IReadOnlyList<TObject> GetObjects<TObject>(
            this IReadOnlyNeoObjectLayerRuntime layer,
            Vector2Int cell)
            where TObject : class, INeoValueReference
        {
            if (layer is null)
                throw new ArgumentNullException(nameof(layer));
            var typedObjects = new List<TObject>();
            foreach (var obj in layer.GetObjects(cell))
            {
                var typed = obj as TObject;
                if (typed is not null)
                {
                    typedObjects.Add(typed);
                }
            }
            return typedObjects;
        }

        public static IReadOnlyList<TObject> GetObjects<TObject>(
            this IReadOnlyNeoObjectLayerRuntime layer)
            where TObject : class, INeoValueReference
        {
            if (layer is null)
                throw new ArgumentNullException(nameof(layer));
            var typedObjects = new List<TObject>();
            foreach (var obj in layer.GetObjects())
            {
                var typed = obj as TObject;
                if (typed is not null)
                {
                    typedObjects.Add(typed);
                }
            }
            return typedObjects;
        }

        /// <summary>
        /// First placed object in the layer (placement order) whose generated
        /// info is <typeparamref name="TObject"/>, or null when none is
        /// placed — the layer-scoped entry point for singleton-style objects,
        /// e.g. <c>content.Objects.GetObject&lt;PlayerSpawnObject&gt;()</c>.
        /// </summary>
        public static TObject? GetObject<TObject>(
            this IReadOnlyNeoObjectLayerRuntime layer)
            where TObject : class, INeoValueReference
        {
            if (layer is null)
                throw new ArgumentNullException(nameof(layer));
            foreach (var obj in layer.GetObjects())
            {
                var typed = obj as TObject;
                if (typed is not null)
                {
                    return typed;
                }
            }
            return null;
        }

        /// <summary>
        /// First placed object across every object layer (layer order, then
        /// placement order) whose generated info is <typeparamref name="TObject"/>,
        /// or null when none is placed. The grid-wide entry point for
        /// singleton-style objects, e.g.
        /// <c>content.GetObject&lt;PlayerSpawnObject&gt;()</c>.
        /// </summary>
        public static TObject? GetObject<TObject>(
            this INeoTileGridContent content)
            where TObject : class, INeoValueReference
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));
            foreach (var layer in content.ObjectLayersInOrder)
            {
                foreach (var obj in layer.GetObjects())
                {
                    var typed = obj as TObject;
                    if (typed is not null)
                    {
                        return typed;
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// Every placed object across every object layer (layer order, then
        /// placement order) whose generated info is <typeparamref name="TObject"/>.
        /// </summary>
        public static IReadOnlyList<TObject> GetObjects<TObject>(
            this INeoTileGridContent content)
            where TObject : class, INeoValueReference
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));
            var typedObjects = new List<TObject>();
            foreach (var layer in content.ObjectLayersInOrder)
            {
                typedObjects.AddRange(layer.GetObjects<TObject>());
            }
            return typedObjects;
        }

        public static NeoGeneratedClassValue? GetTile(
            this INeoTileGridContent content,
            Vector2Int cell)
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));
            return TopTile<NeoGeneratedClassValue>(content, null, cell);
        }

        public static IReadOnlyList<NeoGeneratedClassValue> GetTiles(
            this INeoTileGridContent content,
            Vector2Int cell)
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));
            var tiles = new List<NeoGeneratedClassValue>();
            foreach (var layer in content.TileLayersInOrder)
            {
                var tile = layer.GetTile(cell);
                if (tile is not null)
                {
                    tiles.Add(tile);
                }
            }
            return tiles;
        }

        public static TTile? GetTile<TTile>(
            this INeoTileGridContent content,
            Vector2Int cell)
            where TTile : class, INeoValueReference
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));
            return TopTile<TTile>(content, null, cell);
        }

        public static IReadOnlyList<TTile> GetTiles<TTile>(
            this INeoTileGridContent content,
            Vector2Int cell)
            where TTile : class, INeoValueReference
        {
            var typedTiles = new List<TTile>();
            foreach (var tile in content.GetTiles(cell))
            {
                var typed = tile as TTile;
                if (typed is not null)
                {
                    typedTiles.Add(typed);
                }
            }
            return typedTiles;
        }

        public static NeoGeneratedClassValue? GetTile(
            this INeoTileGridContent content,
            INeoValueReference source,
            Vector2Int cell)
        {
            string? sourceValueId = SourceValueId(source);
            return string.IsNullOrEmpty(sourceValueId)
                ? null
                : TopTile<NeoGeneratedClassValue>(content, sourceValueId, cell);
        }

        public static IReadOnlyList<NeoGeneratedClassValue> GetTiles(
            this INeoTileGridContent content,
            INeoValueReference source,
            Vector2Int cell)
        {
            string? sourceValueId = SourceValueId(source);
            if (string.IsNullOrEmpty(sourceValueId))
            {
                return Array.Empty<NeoGeneratedClassValue>();
            }

            var tiles = new List<NeoGeneratedClassValue>();
            foreach (var layer in content.TileLayersInOrder)
            {
                var tile = LayerTile(layer, sourceValueId, cell);
                if (tile is not null)
                    tiles.Add(tile);
            }
            return tiles;
        }

        public static TTile? GetTile<TTile>(
            this INeoTileGridContent content,
            INeoValueReference source,
            Vector2Int cell)
            where TTile : class, INeoValueReference
        {
            string? sourceValueId = SourceValueId(source);
            return string.IsNullOrEmpty(sourceValueId)
                ? null
                : TopTile<TTile>(content, sourceValueId, cell);
        }

        private static string? SourceValueId(INeoValueReference source)
        {
            if (source is null)
                throw new ArgumentNullException(nameof(source));
            return source.valueId;
        }

        /// <summary>
        /// The cell's tile on the topmost layer that has one — the last entry
        /// <c>GetTiles</c> would list — without resolving the layers beneath.
        /// </summary>
        private static TTile? TopTile<TTile>(INeoTileGridContent content, string? sourceValueId, Vector2Int cell)
            where TTile : class
        {
            IReadOnlyList<IReadOnlyNeoTileLayerRuntime> layers = content.TileLayersInOrder;
            for (int i = layers.Count - 1; i >= 0; i--)
            {
                if (LayerTile(layers[i], sourceValueId, cell) is TTile tile)
                    return tile;
            }
            return null;
        }

        /// <summary>A layer's tile at the cell; with a source, only the tile that source's link produced.</summary>
        private static NeoGeneratedClassValue? LayerTile(
            IReadOnlyNeoTileLayerRuntime layer,
            string? sourceValueId,
            Vector2Int cell)
        {
            if (sourceValueId is null)
                return layer.GetTile(cell);
            var tile = NeoWorldLayerRuntimeSupport.GetTile(layer, cell);
            return tile is not null
                && tile.SourceKind == NeoTileOutputSourceKind.TileLayerLink
                && string.Equals(tile.SourceTileLayerLinkId, sourceValueId, StringComparison.Ordinal)
                    ? tile.Tile
                    : null;
        }

        public static IReadOnlyList<TTile> GetTiles<TTile>(
            this INeoTileGridContent content,
            INeoValueReference source,
            Vector2Int cell)
            where TTile : class, INeoValueReference
        {
            var typedTiles = new List<TTile>();
            foreach (var tile in content.GetTiles(source, cell))
            {
                var typed = tile as TTile;
                if (typed is not null)
                {
                    typedTiles.Add(typed);
                }
            }
            return typedTiles;
        }

        public static NeoGeneratedClassValue? GetTile(
            this INeoValueReference source,
            INeoTileGridContent content,
            Vector2Int cell)
        {
            return content.GetTile(source, cell);
        }

        public static IReadOnlyList<NeoGeneratedClassValue> GetTiles(
            this INeoValueReference source,
            INeoTileGridContent content,
            Vector2Int cell)
        {
            return content.GetTiles(source, cell);
        }

        public static TTile? GetTile<TTile>(
            this INeoValueReference source,
            INeoTileGridContent content,
            Vector2Int cell)
            where TTile : class, INeoValueReference
        {
            return content.GetTile<TTile>(source, cell);
        }

        public static IReadOnlyList<TTile> GetTiles<TTile>(
            this INeoValueReference source,
            INeoTileGridContent content,
            Vector2Int cell)
            where TTile : class, INeoValueReference
        {
            return content.GetTiles<TTile>(source, cell);
        }

        public static NeoGeneratedClassValue? GetObject(
            this INeoTileGridContent content,
            Vector2Int cell)
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));
            return TopObject<NeoGeneratedClassValue>(content, null, cell);
        }

        public static IReadOnlyList<NeoGeneratedClassValue> GetObjects(
            this INeoTileGridContent content,
            Vector2Int cell)
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));
            var objects = new List<NeoGeneratedClassValue>();
            foreach (var layer in content.ObjectLayersInOrder)
            {
                objects.AddRange(layer.GetObjects(cell));
            }
            return objects;
        }

        public static TObject? GetObject<TObject>(
            this INeoTileGridContent content,
            Vector2Int cell)
            where TObject : class, INeoValueReference
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));
            return TopObject<TObject>(content, null, cell);
        }

        public static IReadOnlyList<TObject> GetObjects<TObject>(
            this INeoTileGridContent content,
            Vector2Int cell)
            where TObject : class, INeoValueReference
        {
            var typedObjects = new List<TObject>();
            foreach (var obj in content.GetObjects(cell))
            {
                var typed = obj as TObject;
                if (typed is not null)
                {
                    typedObjects.Add(typed);
                }
            }
            return typedObjects;
        }

        public static NeoGeneratedClassValue? GetObject(
            this INeoTileGridContent content,
            INeoValueReference source,
            Vector2Int cell)
        {
            string? sourceValueId = SourceValueId(source);
            return string.IsNullOrEmpty(sourceValueId)
                ? null
                : TopObject<NeoGeneratedClassValue>(content, sourceValueId, cell);
        }

        public static IReadOnlyList<NeoGeneratedClassValue> GetObjects(
            this INeoTileGridContent content,
            INeoValueReference source,
            Vector2Int cell)
        {
            string? sourceValueId = SourceValueId(source);
            if (string.IsNullOrEmpty(sourceValueId))
            {
                return Array.Empty<NeoGeneratedClassValue>();
            }

            var objects = new List<NeoGeneratedClassValue>();
            foreach (var obj in content.GetObjects(cell))
            {
                if (!string.Equals(obj.valueId, sourceValueId, StringComparison.Ordinal))
                    continue;
                objects.Add(obj);
            }
            return objects;
        }

        public static TObject? GetObject<TObject>(
            this INeoTileGridContent content,
            INeoValueReference source,
            Vector2Int cell)
            where TObject : class, INeoValueReference
        {
            string? sourceValueId = SourceValueId(source);
            return string.IsNullOrEmpty(sourceValueId)
                ? null
                : TopObject<TObject>(content, sourceValueId, cell);
        }

        /// <summary>
        /// The cell's last object on the topmost layer that has a match — the
        /// last entry <c>GetObjects</c> would list — without resolving the
        /// layers beneath.
        /// </summary>
        private static TObject? TopObject<TObject>(INeoTileGridContent content, string? sourceValueId, Vector2Int cell)
            where TObject : class
        {
            IReadOnlyList<IReadOnlyNeoObjectLayerRuntime> layers = content.ObjectLayersInOrder;
            for (int i = layers.Count - 1; i >= 0; i--)
            {
                IReadOnlyList<NeoGeneratedClassValue> objects = layers[i].GetObjects(cell);
                for (int j = objects.Count - 1; j >= 0; j--)
                {
                    if (objects[j] is TObject match
                        && (sourceValueId is null
                            || string.Equals(objects[j].valueId, sourceValueId, StringComparison.Ordinal)))
                    {
                        return match;
                    }
                }
            }
            return null;
        }

        public static IReadOnlyList<TObject> GetObjects<TObject>(
            this INeoTileGridContent content,
            INeoValueReference source,
            Vector2Int cell)
            where TObject : class, INeoValueReference
        {
            var typedObjects = new List<TObject>();
            foreach (var obj in content.GetObjects(source, cell))
            {
                var typed = obj as TObject;
                if (typed is not null)
                {
                    typedObjects.Add(typed);
                }
            }
            return typedObjects;
        }

        public static NeoGeneratedClassValue? GetObject(
            this INeoValueReference source,
            INeoTileGridContent content,
            Vector2Int cell)
        {
            return content.GetObject(source, cell);
        }

        public static IReadOnlyList<NeoGeneratedClassValue> GetObjects(
            this INeoValueReference source,
            INeoTileGridContent content,
            Vector2Int cell)
        {
            return content.GetObjects(source, cell);
        }

        public static TObject? GetObject<TObject>(
            this INeoValueReference source,
            INeoTileGridContent content,
            Vector2Int cell)
            where TObject : class, INeoValueReference
        {
            return content.GetObject<TObject>(source, cell);
        }

        public static IReadOnlyList<TObject> GetObjects<TObject>(
            this INeoValueReference source,
            INeoTileGridContent content,
            Vector2Int cell)
            where TObject : class, INeoValueReference
        {
            return content.GetObjects<TObject>(source, cell);
        }

        // --- NeoCellPattern overloads ---
        // Single-result pattern queries return the first match in pattern order, so
        // center-out patterns mean "the nearest match". Multi-result pattern queries
        // concatenate per-cell results in pattern order.

        public static NeoGeneratedClassValue? GetTile(
            this IReadOnlyNeoTileLayerRuntime layer,
            Vector2Int origin,
            INeoCellPattern pattern)
        {
            if (layer is null)
                throw new ArgumentNullException(nameof(layer));
            if (pattern is null)
                throw new ArgumentNullException(nameof(pattern));
            for (int index = 0, count = pattern.Count; index < count; index++)
            {
                Vector2Int cell = origin + pattern[index];
                var tile = layer.GetTile(cell);
                if (tile is not null)
                    return tile;
            }
            return null;
        }

        public static IReadOnlyList<NeoGeneratedClassValue> GetTiles(
            this IReadOnlyNeoTileLayerRuntime layer,
            Vector2Int origin,
            INeoCellPattern pattern)
        {
            if (layer is null)
                throw new ArgumentNullException(nameof(layer));
            if (pattern is null)
                throw new ArgumentNullException(nameof(pattern));
            var tiles = new List<NeoGeneratedClassValue>();
            for (int index = 0, count = pattern.Count; index < count; index++)
            {
                Vector2Int cell = origin + pattern[index];
                var tile = layer.GetTile(cell);
                if (tile is not null)
                {
                    tiles.Add(tile);
                }
            }
            return tiles;
        }

        public static TTile? GetTile<TTile>(
            this IReadOnlyNeoTileLayerRuntime layer,
            Vector2Int origin,
            INeoCellPattern pattern)
            where TTile : class, INeoValueReference
        {
            if (layer is null)
                throw new ArgumentNullException(nameof(layer));
            if (pattern is null)
                throw new ArgumentNullException(nameof(pattern));
            for (int index = 0, count = pattern.Count; index < count; index++)
            {
                Vector2Int cell = origin + pattern[index];
                var tile = layer.GetTile<TTile>(cell);
                if (tile is not null)
                    return tile;
            }
            return null;
        }

        public static IReadOnlyList<TTile> GetTiles<TTile>(
            this IReadOnlyNeoTileLayerRuntime layer,
            Vector2Int origin,
            INeoCellPattern pattern)
            where TTile : class, INeoValueReference
        {
            if (layer is null)
                throw new ArgumentNullException(nameof(layer));
            if (pattern is null)
                throw new ArgumentNullException(nameof(pattern));
            var tiles = new List<TTile>();
            for (int index = 0, count = pattern.Count; index < count; index++)
            {
                Vector2Int cell = origin + pattern[index];
                var tile = layer.GetTile<TTile>(cell);
                if (tile is not null)
                {
                    tiles.Add(tile);
                }
            }
            return tiles;
        }

        public static NeoGeneratedClassValue? GetObject(
            this IReadOnlyNeoObjectLayerRuntime layer,
            Vector2Int origin,
            INeoCellPattern pattern)
        {
            if (layer is null)
                throw new ArgumentNullException(nameof(layer));
            if (pattern is null)
                throw new ArgumentNullException(nameof(pattern));
            for (int index = 0, count = pattern.Count; index < count; index++)
            {
                Vector2Int cell = origin + pattern[index];
                var obj = layer.GetObject(cell);
                if (obj is not null)
                    return obj;
            }
            return null;
        }

        public static IReadOnlyList<NeoGeneratedClassValue> GetObjects(
            this IReadOnlyNeoObjectLayerRuntime layer,
            Vector2Int origin,
            INeoCellPattern pattern)
        {
            if (layer is null)
                throw new ArgumentNullException(nameof(layer));
            if (pattern is null)
                throw new ArgumentNullException(nameof(pattern));
            var objects = new List<NeoGeneratedClassValue>();
            for (int index = 0, count = pattern.Count; index < count; index++)
            {
                Vector2Int cell = origin + pattern[index];
                objects.AddRange(layer.GetObjects(cell));
            }
            return objects;
        }

        public static TObject? GetObject<TObject>(
            this IReadOnlyNeoObjectLayerRuntime layer,
            Vector2Int origin,
            INeoCellPattern pattern)
            where TObject : class, INeoValueReference
        {
            if (layer is null)
                throw new ArgumentNullException(nameof(layer));
            if (pattern is null)
                throw new ArgumentNullException(nameof(pattern));
            for (int index = 0, count = pattern.Count; index < count; index++)
            {
                Vector2Int cell = origin + pattern[index];
                var typedObjects = layer.GetObjects<TObject>(cell);
                if (typedObjects.Count > 0)
                    return typedObjects[0];
            }
            return null;
        }

        public static IReadOnlyList<TObject> GetObjects<TObject>(
            this IReadOnlyNeoObjectLayerRuntime layer,
            Vector2Int origin,
            INeoCellPattern pattern)
            where TObject : class, INeoValueReference
        {
            if (layer is null)
                throw new ArgumentNullException(nameof(layer));
            if (pattern is null)
                throw new ArgumentNullException(nameof(pattern));
            var typedObjects = new List<TObject>();
            for (int index = 0, count = pattern.Count; index < count; index++)
            {
                Vector2Int cell = origin + pattern[index];
                typedObjects.AddRange(layer.GetObjects<TObject>(cell));
            }
            return typedObjects;
        }

        public static NeoGeneratedClassValue? GetTile(
            this INeoTileGridContent content,
            Vector2Int origin,
            INeoCellPattern pattern)
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));
            if (pattern is null)
                throw new ArgumentNullException(nameof(pattern));
            for (int index = 0, count = pattern.Count; index < count; index++)
            {
                Vector2Int cell = origin + pattern[index];
                var tile = content.GetTile(cell);
                if (tile is not null)
                    return tile;
            }
            return null;
        }

        public static IReadOnlyList<NeoGeneratedClassValue> GetTiles(
            this INeoTileGridContent content,
            Vector2Int origin,
            INeoCellPattern pattern)
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));
            if (pattern is null)
                throw new ArgumentNullException(nameof(pattern));
            var tiles = new List<NeoGeneratedClassValue>();
            for (int index = 0, count = pattern.Count; index < count; index++)
            {
                Vector2Int cell = origin + pattern[index];
                tiles.AddRange(content.GetTiles(cell));
            }
            return tiles;
        }

        public static TTile? GetTile<TTile>(
            this INeoTileGridContent content,
            Vector2Int origin,
            INeoCellPattern pattern)
            where TTile : class, INeoValueReference
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));
            if (pattern is null)
                throw new ArgumentNullException(nameof(pattern));
            for (int index = 0, count = pattern.Count; index < count; index++)
            {
                Vector2Int cell = origin + pattern[index];
                var tile = content.GetTile<TTile>(cell);
                if (tile is not null)
                    return tile;
            }
            return null;
        }

        public static IReadOnlyList<TTile> GetTiles<TTile>(
            this INeoTileGridContent content,
            Vector2Int origin,
            INeoCellPattern pattern)
            where TTile : class, INeoValueReference
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));
            if (pattern is null)
                throw new ArgumentNullException(nameof(pattern));
            var tiles = new List<TTile>();
            for (int index = 0, count = pattern.Count; index < count; index++)
            {
                Vector2Int cell = origin + pattern[index];
                tiles.AddRange(content.GetTiles<TTile>(cell));
            }
            return tiles;
        }

        public static NeoGeneratedClassValue? GetObject(
            this INeoTileGridContent content,
            Vector2Int origin,
            INeoCellPattern pattern)
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));
            if (pattern is null)
                throw new ArgumentNullException(nameof(pattern));
            for (int index = 0, count = pattern.Count; index < count; index++)
            {
                Vector2Int cell = origin + pattern[index];
                var obj = content.GetObject(cell);
                if (obj is not null)
                    return obj;
            }
            return null;
        }

        public static IReadOnlyList<NeoGeneratedClassValue> GetObjects(
            this INeoTileGridContent content,
            Vector2Int origin,
            INeoCellPattern pattern)
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));
            if (pattern is null)
                throw new ArgumentNullException(nameof(pattern));
            var objects = new List<NeoGeneratedClassValue>();
            for (int index = 0, count = pattern.Count; index < count; index++)
            {
                Vector2Int cell = origin + pattern[index];
                objects.AddRange(content.GetObjects(cell));
            }
            return objects;
        }

        public static TObject? GetObject<TObject>(
            this INeoTileGridContent content,
            Vector2Int origin,
            INeoCellPattern pattern)
            where TObject : class, INeoValueReference
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));
            if (pattern is null)
                throw new ArgumentNullException(nameof(pattern));
            for (int index = 0, count = pattern.Count; index < count; index++)
            {
                Vector2Int cell = origin + pattern[index];
                var typedObjects = content.GetObjects<TObject>(cell);
                if (typedObjects.Count > 0)
                    return typedObjects[0];
            }
            return null;
        }

        public static IReadOnlyList<TObject> GetObjects<TObject>(
            this INeoTileGridContent content,
            Vector2Int origin,
            INeoCellPattern pattern)
            where TObject : class, INeoValueReference
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));
            if (pattern is null)
                throw new ArgumentNullException(nameof(pattern));
            var typedObjects = new List<TObject>();
            for (int index = 0, count = pattern.Count; index < count; index++)
            {
                Vector2Int cell = origin + pattern[index];
                typedObjects.AddRange(content.GetObjects<TObject>(cell));
            }
            return typedObjects;
        }

        public static NeoGeneratedClassValue? GetTile(
            this INeoTileGridContent content,
            INeoValueReference source,
            Vector2Int origin,
            INeoCellPattern pattern)
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));
            if (pattern is null)
                throw new ArgumentNullException(nameof(pattern));
            for (int index = 0, count = pattern.Count; index < count; index++)
            {
                Vector2Int cell = origin + pattern[index];
                var tile = content.GetTile(source, cell);
                if (tile is not null)
                    return tile;
            }
            return null;
        }

        public static IReadOnlyList<NeoGeneratedClassValue> GetTiles(
            this INeoTileGridContent content,
            INeoValueReference source,
            Vector2Int origin,
            INeoCellPattern pattern)
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));
            if (pattern is null)
                throw new ArgumentNullException(nameof(pattern));
            var tiles = new List<NeoGeneratedClassValue>();
            for (int index = 0, count = pattern.Count; index < count; index++)
            {
                Vector2Int cell = origin + pattern[index];
                tiles.AddRange(content.GetTiles(source, cell));
            }
            return tiles;
        }

        public static TTile? GetTile<TTile>(
            this INeoTileGridContent content,
            INeoValueReference source,
            Vector2Int origin,
            INeoCellPattern pattern)
            where TTile : class, INeoValueReference
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));
            if (pattern is null)
                throw new ArgumentNullException(nameof(pattern));
            for (int index = 0, count = pattern.Count; index < count; index++)
            {
                Vector2Int cell = origin + pattern[index];
                var tile = content.GetTile<TTile>(source, cell);
                if (tile is not null)
                    return tile;
            }
            return null;
        }

        public static IReadOnlyList<TTile> GetTiles<TTile>(
            this INeoTileGridContent content,
            INeoValueReference source,
            Vector2Int origin,
            INeoCellPattern pattern)
            where TTile : class, INeoValueReference
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));
            if (pattern is null)
                throw new ArgumentNullException(nameof(pattern));
            var tiles = new List<TTile>();
            for (int index = 0, count = pattern.Count; index < count; index++)
            {
                Vector2Int cell = origin + pattern[index];
                tiles.AddRange(content.GetTiles<TTile>(source, cell));
            }
            return tiles;
        }

        public static NeoGeneratedClassValue? GetObject(
            this INeoTileGridContent content,
            INeoValueReference source,
            Vector2Int origin,
            INeoCellPattern pattern)
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));
            if (pattern is null)
                throw new ArgumentNullException(nameof(pattern));
            for (int index = 0, count = pattern.Count; index < count; index++)
            {
                Vector2Int cell = origin + pattern[index];
                var obj = content.GetObject(source, cell);
                if (obj is not null)
                    return obj;
            }
            return null;
        }

        public static IReadOnlyList<NeoGeneratedClassValue> GetObjects(
            this INeoTileGridContent content,
            INeoValueReference source,
            Vector2Int origin,
            INeoCellPattern pattern)
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));
            if (pattern is null)
                throw new ArgumentNullException(nameof(pattern));
            var objects = new List<NeoGeneratedClassValue>();
            for (int index = 0, count = pattern.Count; index < count; index++)
            {
                Vector2Int cell = origin + pattern[index];
                objects.AddRange(content.GetObjects(source, cell));
            }
            return objects;
        }

        public static TObject? GetObject<TObject>(
            this INeoTileGridContent content,
            INeoValueReference source,
            Vector2Int origin,
            INeoCellPattern pattern)
            where TObject : class, INeoValueReference
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));
            if (pattern is null)
                throw new ArgumentNullException(nameof(pattern));
            for (int index = 0, count = pattern.Count; index < count; index++)
            {
                Vector2Int cell = origin + pattern[index];
                var typedObjects = content.GetObjects<TObject>(source, cell);
                if (typedObjects.Count > 0)
                    return typedObjects[0];
            }
            return null;
        }

        public static IReadOnlyList<TObject> GetObjects<TObject>(
            this INeoTileGridContent content,
            INeoValueReference source,
            Vector2Int origin,
            INeoCellPattern pattern)
            where TObject : class, INeoValueReference
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));
            if (pattern is null)
                throw new ArgumentNullException(nameof(pattern));
            var typedObjects = new List<TObject>();
            for (int index = 0, count = pattern.Count; index < count; index++)
            {
                Vector2Int cell = origin + pattern[index];
                typedObjects.AddRange(content.GetObjects<TObject>(source, cell));
            }
            return typedObjects;
        }

        public static NeoGeneratedClassValue? GetTile(
            this INeoValueReference source,
            INeoTileGridContent content,
            Vector2Int origin,
            INeoCellPattern pattern)
        {
            return content.GetTile(source, origin, pattern);
        }

        public static IReadOnlyList<NeoGeneratedClassValue> GetTiles(
            this INeoValueReference source,
            INeoTileGridContent content,
            Vector2Int origin,
            INeoCellPattern pattern)
        {
            return content.GetTiles(source, origin, pattern);
        }

        public static TTile? GetTile<TTile>(
            this INeoValueReference source,
            INeoTileGridContent content,
            Vector2Int origin,
            INeoCellPattern pattern)
            where TTile : class, INeoValueReference
        {
            return content.GetTile<TTile>(source, origin, pattern);
        }

        public static IReadOnlyList<TTile> GetTiles<TTile>(
            this INeoValueReference source,
            INeoTileGridContent content,
            Vector2Int origin,
            INeoCellPattern pattern)
            where TTile : class, INeoValueReference
        {
            return content.GetTiles<TTile>(source, origin, pattern);
        }

        public static NeoGeneratedClassValue? GetObject(
            this INeoValueReference source,
            INeoTileGridContent content,
            Vector2Int origin,
            INeoCellPattern pattern)
        {
            return content.GetObject(source, origin, pattern);
        }

        public static IReadOnlyList<NeoGeneratedClassValue> GetObjects(
            this INeoValueReference source,
            INeoTileGridContent content,
            Vector2Int origin,
            INeoCellPattern pattern)
        {
            return content.GetObjects(source, origin, pattern);
        }

        public static TObject? GetObject<TObject>(
            this INeoValueReference source,
            INeoTileGridContent content,
            Vector2Int origin,
            INeoCellPattern pattern)
            where TObject : class, INeoValueReference
        {
            return content.GetObject<TObject>(source, origin, pattern);
        }

        public static IReadOnlyList<TObject> GetObjects<TObject>(
            this INeoValueReference source,
            INeoTileGridContent content,
            Vector2Int origin,
            INeoCellPattern pattern)
            where TObject : class, INeoValueReference
        {
            return content.GetObjects<TObject>(source, origin, pattern);
        }

        /// <summary>
        /// The cell-space bounding box of every tile and object in the content —
        /// e.g. for framing a camera. Position is the minimum occupied cell and
        /// size spans the occupied cells (z flattened to a depth of 1). Size is
        /// zero when the content has no tiles or objects.
        /// </summary>
        public static BoundsInt ComputeCellBounds(this INeoTileGridContent content)
        {
            if (content is null)
                throw new ArgumentNullException(nameof(content));

            bool hasCells = false;
            int minX = 0, minY = 0, maxX = 0, maxY = 0;

            void Include(Vector2Int cell)
            {
                if (!hasCells)
                {
                    minX = maxX = cell.x;
                    minY = maxY = cell.y;
                    hasCells = true;
                    return;
                }

                minX = Mathf.Min(minX, cell.x);
                minY = Mathf.Min(minY, cell.y);
                maxX = Mathf.Max(maxX, cell.x);
                maxY = Mathf.Max(maxY, cell.y);
            }

            foreach (var layer in content.TileLayersInOrder)
            {
                foreach (var tile in NeoWorldLayerRuntimeSupport.GetRenderSnapshot(layer).Winners)
                {
                    Include(tile.Cell);
                }
            }

            foreach (var layer in content.ObjectLayersInOrder)
            {
                foreach (var obj in NeoWorldLayerRuntimeSupport.GetObjects(layer))
                {
                    if (obj.Footprint.Count == 0)
                    {
                        Include(obj.Cell);
                        continue;
                    }
                    foreach (var cell in obj.Footprint)
                    {
                        Include(cell);
                    }
                }
            }

            if (!hasCells)
            {
                return new BoundsInt();
            }

            return new BoundsInt(
                new Vector3Int(minX, minY, 0),
                new Vector3Int(maxX - minX + 1, maxY - minY + 1, 1));
        }
    }

    public sealed class NeoTileGridChangedArgs
    {
        public NeoTileGridChangedArgs(
            string gridValueId,
            IReadOnlyList<NeoTileLayerChangedArgs>? tileLayers = null,
            IReadOnlyList<NeoObjectLayerChangedArgs>? objectLayers = null,
            NeoChangeSource source = NeoChangeSource.Local)
        {
            GridValueId = gridValueId ?? throw new ArgumentNullException(nameof(gridValueId));
            TileLayers = tileLayers ?? Array.Empty<NeoTileLayerChangedArgs>();
            ObjectLayers = objectLayers ?? Array.Empty<NeoObjectLayerChangedArgs>();
            Source = source;
        }

        public string GridValueId
        {
            get;
        }
        public IReadOnlyList<NeoTileLayerChangedArgs> TileLayers
        {
            get;
        }
        public IReadOnlyList<NeoObjectLayerChangedArgs> ObjectLayers
        {
            get;
        }
        public NeoChangeSource Source
        {
            get;
        }
    }

    public enum NeoTileGridChangeSourceKind
    {
        Direct = 0,
        TileLayerLink = 1,
        ObjectLayer = 2,
    }

    public sealed class NeoTileLayerChangedArgs
    {
        public NeoTileLayerChangedArgs(
            string layerId,
            IReadOnlyList<Vector2Int> cellsToClear,
            IReadOnlyList<Vector2Int> cellsToSetOrRefresh,
            NeoTileGridChangeSourceKind sourceKind,
            string? sourceId)
        {
            LayerId = layerId ?? throw new ArgumentNullException(nameof(layerId));
            CellsToClear = cellsToClear ?? throw new ArgumentNullException(nameof(cellsToClear));
            CellsToSetOrRefresh = cellsToSetOrRefresh ?? throw new ArgumentNullException(nameof(cellsToSetOrRefresh));
            if (CellsToClear.Count == 0 && CellsToSetOrRefresh.Count == 0)
            {
                throw new ArgumentException(
                    "Tile layer changes must include explicit cells to clear or set/refresh.");
            }
            SourceKind = sourceKind;
            SourceId = sourceId;
            ChangedCells = NeoTileGridChangedArgsSupport.UnionCells(
                CellsToClear,
                CellsToSetOrRefresh);
        }

        // A winner-only recolor or a clear of disjoint ranges already
        // produces unique coordinates. Do not deduplicate them a second time.
        internal NeoTileLayerChangedArgs(string layerId, List<Vector2Int> cells, bool cleared = false)
        {
            LayerId = layerId;
            CellsToClear = cleared ? cells : Array.Empty<Vector2Int>();
            CellsToSetOrRefresh = cleared ? Array.Empty<Vector2Int>() : cells;
            ChangedCells = cells;
            SourceKind = NeoTileGridChangeSourceKind.Direct;
        }

        public string LayerId
        {
            get;
        }
        public IReadOnlyList<Vector2Int> CellsToClear
        {
            get;
        }
        public IReadOnlyList<Vector2Int> CellsToSetOrRefresh
        {
            get;
        }
        public NeoTileGridChangeSourceKind SourceKind
        {
            get;
        }
        public string? SourceId
        {
            get;
        }
        public IReadOnlyList<Vector2Int> ChangedCells
        {
            get;
        }
    }

    public sealed class NeoObjectLayerChangedArgs
    {
        internal bool PositionsOnly
        {
            get; set;
        }
        public NeoObjectLayerChangedArgs(
            string layerId,
            IReadOnlyList<NeoObjectInstanceId> removedInstances,
            IReadOnlyList<NeoObjectInstanceId> addedOrChangedInstances,
            IReadOnlyList<Vector2Int> changedCells,
            NeoTileGridChangeSourceKind sourceKind,
            string? sourceId)
        {
            LayerId = layerId ?? throw new ArgumentNullException(nameof(layerId));
            RemovedInstances = removedInstances ?? throw new ArgumentNullException(nameof(removedInstances));
            AddedOrChangedInstances = addedOrChangedInstances ?? throw new ArgumentNullException(nameof(addedOrChangedInstances));
            ChangedCells = changedCells ?? throw new ArgumentNullException(nameof(changedCells));
            if (RemovedInstances.Count == 0 && AddedOrChangedInstances.Count == 0 && ChangedCells.Count == 0)
            {
                throw new ArgumentException(
                    "Object layer changes must include explicit instances or cells.");
            }
            SourceKind = sourceKind;
            SourceId = sourceId;
            ChangedInstances = NeoTileGridChangedArgsSupport.UnionInstances(
                RemovedInstances,
                AddedOrChangedInstances);
        }

        public string LayerId
        {
            get;
        }
        public IReadOnlyList<NeoObjectInstanceId> RemovedInstances
        {
            get;
        }
        public IReadOnlyList<NeoObjectInstanceId> AddedOrChangedInstances
        {
            get;
        }
        public IReadOnlyList<NeoObjectInstanceId> ChangedInstances
        {
            get;
        }
        public IReadOnlyList<Vector2Int> ChangedCells
        {
            get;
        }
        public NeoTileGridChangeSourceKind SourceKind
        {
            get;
        }
        public string? SourceId
        {
            get;
        }
    }

    internal static class NeoTileGridChangedArgsSupport
    {
        public static IReadOnlyList<Vector2Int> UnionCells(
            IReadOnlyList<Vector2Int> first,
            IReadOnlyList<Vector2Int> second) => Union(first, second);

        public static IReadOnlyList<NeoObjectInstanceId> UnionInstances(
            IReadOnlyList<NeoObjectInstanceId> first,
            IReadOnlyList<NeoObjectInstanceId> second) => Union(first, second);

        private static IReadOnlyList<T> Union<T>(IReadOnlyList<T> first, IReadOnlyList<T> second)
        {
            var result = new List<T>(first.Count + second.Count);
            var seen = new HashSet<T>();
            foreach (var item in first)
                if (seen.Add(item))
                    result.Add(item);
            foreach (var item in second)
                if (seen.Add(item))
                    result.Add(item);
            return result;
        }
    }
}
