// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using JsonMember = NeoCompose.Runtime.Json.Member;

namespace NeoCompose.Runtime
{
    public readonly struct NeoTileInstanceId : IEquatable<NeoTileInstanceId>
    {
        public string Value
        {
            get;
        }

        public NeoTileInstanceId(string value)
        {
            Value = value ?? throw new ArgumentNullException(nameof(value));
        }

        public bool Equals(NeoTileInstanceId other) => Value == other.Value;
        public override bool Equals(object? obj) => obj is NeoTileInstanceId other && Equals(other);
        public override int GetHashCode() => Value.GetHashCode();
        public override string ToString() => Value;
        public static implicit operator string(NeoTileInstanceId id) => id.Value;
        public static implicit operator NeoTileInstanceId(string value) => new(value);
    }

    public readonly struct NeoObjectInstanceId : IEquatable<NeoObjectInstanceId>
    {
        public string Value
        {
            get;
        }

        public NeoObjectInstanceId(string value)
        {
            Value = value ?? throw new ArgumentNullException(nameof(value));
        }

        public bool Equals(NeoObjectInstanceId other) => Value == other.Value;
        public override bool Equals(object? obj) => obj is NeoObjectInstanceId other && Equals(other);
        public override int GetHashCode() => Value.GetHashCode();
        public override string ToString() => Value;
        public static implicit operator string(NeoObjectInstanceId id) => id.Value;
        public static implicit operator NeoObjectInstanceId(string value) => new(value);
    }

    public enum NeoTileOutputSourceKind
    {
        Direct = 0,
        TileLayerLink = 1,
    }

    public sealed class NeoPlacementOutcome
    {
        public bool Ok
        {
            get;
        }
        public string? ErrorCode
        {
            get;
        }
        public string? Message
        {
            get;
        }

        private NeoPlacementOutcome(bool ok, string? errorCode, string? message)
        {
            Ok = ok;
            ErrorCode = errorCode;
            Message = message;
        }

        private static readonly NeoPlacementOutcome success = new(true, null, null);
        public static NeoPlacementOutcome Success() => success;

        public static NeoPlacementOutcome Error(string errorCode, string message) =>
            new(false, errorCode, message);
    }

    /// <summary>
    /// Optional gameplay validation hook for writable TileGrid primitives.
    /// Built-in validation failures return <see cref="NeoPlacementOutcome"/>;
    /// lifecycle hooks run after those checks and before data is written, so
    /// game code may throw to reject domain-specific placements.
    /// </summary>
    public class NeoTileGridLifecycle
    {
        public virtual void OnGridLoaded(NeoTileGridLoadedContext context)
        {
        }
        public virtual void OnTileLayerCreated(NeoTileLayerContext context)
        {
        }
        public virtual void OnObjectLayerCreated(NeoObjectLayerContext context)
        {
        }

        /// <summary>
        /// Render-time filter for object instances. Return false to skip rendering
        /// an instance (e.g. authoring markers like spawn points). Presentation
        /// only — the instance stays in the grid data and in queries.
        /// </summary>
        public virtual bool ShouldRenderObject(NeoObjectRenderContext context) => true;
        public virtual void BeforeSetTile(NeoTileSetContext context)
        {
        }
        public virtual void BeforeConvertTile(NeoTileConvertContext context)
        {
        }
        public virtual void BeforeResetTile(NeoTileResetContext context)
        {
        }
        public virtual void BeforeRemoveTile(NeoTileRemoveContext context)
        {
        }
        public virtual void BeforeSpawnObject(NeoObjectSpawnContext context)
        {
        }
        public virtual void BeforeDespawnObject(NeoObjectDespawnContext context)
        {
        }
    }

    public sealed class NeoTileGridLoadedContext
    {
        public NeoTileGridLoadedContext(NeoTileGridRenderer renderer, NeoReadOnlyTileGridPrimitive primitive)
        {
            Renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
            Primitive = primitive ?? throw new ArgumentNullException(nameof(primitive));
        }

        public NeoTileGridRenderer Renderer
        {
            get;
        }
        public NeoReadOnlyTileGridPrimitive Primitive
        {
            get;
        }
    }

    public sealed class NeoTileLayerContext
    {
        public NeoTileLayerContext(
            NeoTileGridRenderer renderer,
            IReadOnlyNeoTileLayerRuntime layer,
            UnityEngine.Tilemaps.Tilemap tilemap)
        {
            Renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
            Layer = layer ?? throw new ArgumentNullException(nameof(layer));
            Tilemap = tilemap ?? throw new ArgumentNullException(nameof(tilemap));
        }

        public NeoTileGridRenderer Renderer
        {
            get;
        }
        public IReadOnlyNeoTileLayerRuntime Layer
        {
            get;
        }
        public UnityEngine.Tilemaps.Tilemap Tilemap
        {
            get;
        }
    }

    public sealed class NeoObjectLayerContext
    {
        public NeoObjectLayerContext(
            NeoTileGridRenderer renderer,
            IReadOnlyNeoObjectLayerRuntime layer,
            GameObject root)
        {
            Renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
            Layer = layer ?? throw new ArgumentNullException(nameof(layer));
            Root = root ?? throw new ArgumentNullException(nameof(root));
        }

        public NeoTileGridRenderer Renderer
        {
            get;
        }
        public IReadOnlyNeoObjectLayerRuntime Layer
        {
            get;
        }
        public GameObject Root
        {
            get;
        }
    }

    public sealed class NeoObjectRenderContext
    {
        public NeoObjectRenderContext(
            NeoTileGridRenderer renderer,
            IReadOnlyNeoObjectLayerRuntime layer,
            NeoGeneratedClassValue instance)
        {
            Renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
            Layer = layer ?? throw new ArgumentNullException(nameof(layer));
            Instance = instance ?? throw new ArgumentNullException(nameof(instance));
        }

        public NeoTileGridRenderer Renderer
        {
            get;
        }
        public IReadOnlyNeoObjectLayerRuntime Layer
        {
            get;
        }
        public NeoGeneratedClassValue Instance
        {
            get;
        }
    }

    public abstract class NeoTileGridMutationContext
    {
        protected NeoTileGridMutationContext(
            NeoTileGridPrimitive grid,
            string layerId,
            Vector2Int cell,
            string? instanceId,
            JObject? existingInstance)
        {
            Grid = grid ?? throw new ArgumentNullException(nameof(grid));
            LayerId = layerId ?? throw new ArgumentNullException(nameof(layerId));
            Cell = cell;
            InstanceId = instanceId;
            ExistingInstance = existingInstance;
        }

        public NeoTileGridPrimitive Grid
        {
            get;
        }
        public string LayerId
        {
            get;
        }
        public Vector2Int Cell
        {
            get;
        }
        public string? InstanceId
        {
            get;
        }
        public JObject? ExistingInstance
        {
            get;
        }
    }

    public sealed class NeoTileSetContext : NeoTileGridMutationContext
    {
        public NeoTileSetContext(
            NeoTileGridPrimitive grid,
            string layerId,
            Vector2Int cell,
            string instanceId,
            NeoGeneratedClassValue tile,
            string tileClassId,
            JObject? existingInstance)
            : base(grid, layerId, cell, instanceId, existingInstance)
        {
            Tile = tile ?? throw new ArgumentNullException(nameof(tile));
            TileClassId = tileClassId ?? throw new ArgumentNullException(nameof(tileClassId));
        }

        public NeoGeneratedClassValue Tile
        {
            get;
        }
        public string TileClassId
        {
            get;
        }
    }

    public sealed class NeoTileConvertContext : NeoTileGridMutationContext
    {
        public NeoTileConvertContext(
            NeoTileGridPrimitive grid,
            string layerId,
            Vector2Int cell,
            string instanceId,
            NeoGeneratedClassValue target,
            string targetClassId,
            JObject existingInstance)
            : base(grid, layerId, cell, instanceId, existingInstance)
        {
            Target = target ?? throw new ArgumentNullException(nameof(target));
            TargetClassId = targetClassId ?? throw new ArgumentNullException(nameof(targetClassId));
        }

        public NeoGeneratedClassValue Target
        {
            get;
        }
        public string TargetClassId
        {
            get;
        }
    }

    public sealed class NeoTileResetContext : NeoTileGridMutationContext
    {
        public NeoTileResetContext(
            NeoTileGridPrimitive grid,
            string layerId,
            Vector2Int cell,
            string instanceId,
            JObject existingInstance)
            : base(grid, layerId, cell, instanceId, existingInstance)
        {
        }
    }

    public sealed class NeoTileRemoveContext : NeoTileGridMutationContext
    {
        public NeoTileRemoveContext(
            NeoTileGridPrimitive grid,
            string layerId,
            Vector2Int cell,
            string instanceId,
            JObject existingInstance)
            : base(grid, layerId, cell, instanceId, existingInstance)
        {
        }
    }

    public sealed class NeoObjectSpawnContext : NeoTileGridMutationContext
    {
        public NeoObjectSpawnContext(
            NeoTileGridPrimitive grid,
            string layerId,
            Vector2Int cell,
            string instanceId,
            NeoGeneratedClassValue obj,
            string? assetValueId,
            string objectClassId)
            : base(grid, layerId, cell, instanceId, null)
        {
            Object = obj ?? throw new ArgumentNullException(nameof(obj));
            AssetValueId = assetValueId;
            ObjectClassId = objectClassId ?? throw new ArgumentNullException(nameof(objectClassId));
        }

        public NeoGeneratedClassValue Object
        {
            get;
        }
        public string? AssetValueId
        {
            get;
        }
        public string ObjectClassId
        {
            get;
        }
    }

    public sealed class NeoObjectDespawnContext : NeoTileGridMutationContext
    {
        public NeoObjectDespawnContext(
            NeoTileGridPrimitive grid,
            string layerId,
            Vector2Int cell,
            string instanceId,
            JObject existingInstance)
            : base(grid, layerId, cell, instanceId, existingInstance)
        {
        }
    }

    public sealed class NeoTileCandidate<TTile>
        where TTile : class, INeoValueReference
    {
        public NeoTileInstanceId InstanceId
        {
            get;
        }
        public Vector2Int Cell
        {
            get;
        }
        public TTile Tile
        {
            get;
        }
        public int Order
        {
            get;
        }

        public NeoTileCandidate(
            NeoTileInstanceId instanceId,
            Vector2Int cell,
            TTile tile,
            int order = 0,
            NeoTileOutputSourceKind sourceKind = NeoTileOutputSourceKind.Direct,
            string? sourceObjectInstanceId = null,
            string? sourceTileLayerLinkId = null)
        {
            InstanceId = instanceId;
            Cell = cell;
            Tile = tile ?? throw new ArgumentNullException(nameof(tile));
            Order = order;
            SourceKind = sourceKind;
            SourceObjectInstanceId = sourceObjectInstanceId;
            SourceTileLayerLinkId = sourceTileLayerLinkId;
        }

        public NeoTileOutputSourceKind SourceKind
        {
            get;
        }
        public string? SourceObjectInstanceId
        {
            get;
        }
        public string? SourceTileLayerLinkId
        {
            get;
        }
    }

    public sealed class NeoTileConflict<TTile>
        where TTile : class, INeoValueReference
    {
        public NeoTileConflict(
            string layerId,
            Vector2Int cell,
            IReadOnlyList<NeoTileCandidate<TTile>> candidates)
        {
            if (candidates == null)
                throw new ArgumentNullException(nameof(candidates));
            LayerId = layerId ?? throw new ArgumentNullException(nameof(layerId));
            Cell = cell;
            Candidates = candidates;
            Winner = candidates.Count == 0 ? null : candidates[candidates.Count - 1];
        }

        public string LayerId
        {
            get;
        }
        public Vector2Int Cell
        {
            get;
        }
        public IReadOnlyList<NeoTileCandidate<TTile>> Candidates
        {
            get;
        }
        public NeoTileCandidate<TTile>? Winner
        {
            get;
        }
        public bool HasConflict => Candidates.Count > 1;
    }

    internal sealed class NeoTileProjection
    {
        public NeoTileProjection(
            NeoTileInstanceId instanceId,
            string layerId,
            Vector2Int cell,
            NeoGeneratedClassValue tile,
            int order,
            NeoTileOutputSourceKind sourceKind = NeoTileOutputSourceKind.Direct,
            string? sourceObjectInstanceId = null,
            string? sourceTileLayerLinkId = null)
        {
            InstanceId = instanceId;
            LayerId = layerId ?? throw new ArgumentNullException(nameof(layerId));
            Cell = cell;
            Info = tile ?? throw new ArgumentNullException(nameof(tile));
            Tile = tile;
            Order = order;
            SourceKind = sourceKind;
            SourceObjectInstanceId = sourceObjectInstanceId;
            SourceTileLayerLinkId = sourceTileLayerLinkId;
        }

        public NeoTileInstanceId InstanceId
        {
            get;
        }
        public string LayerId
        {
            get;
        }
        public Vector2Int Cell
        {
            get;
        }
        public INeoValueReference Info
        {
            get;
        }
        public NeoGeneratedClassValue Tile
        {
            get;
        }
        public int Order
        {
            get;
        }
        public NeoTileOutputSourceKind SourceKind
        {
            get;
        }
        public string? SourceObjectInstanceId
        {
            get;
        }
        public string? SourceTileLayerLinkId
        {
            get;
        }

        public bool TryGetTile<TTile>([NotNullWhen(true)] out TTile? tile)
            where TTile : class, INeoValueReference
        {
            tile = Info as TTile;
            return tile != null;
        }

        public TTile? As<TTile>() where TTile : class, INeoValueReference => Info as TTile;
    }

    internal sealed class NeoObjectProjection
    {
        public NeoObjectProjection(
            NeoObjectInstanceId instanceId,
            string layerId,
            Vector2Int cell,
            IReadOnlyList<Vector2Int> footprint,
            NeoGeneratedClassValue obj,
            int order)
        {
            InstanceId = instanceId;
            LayerId = layerId ?? throw new ArgumentNullException(nameof(layerId));
            Cell = cell;
            Footprint = footprint ?? throw new ArgumentNullException(nameof(footprint));
            Info = obj ?? throw new ArgumentNullException(nameof(obj));
            Object = obj;
            Order = order;
        }

        public NeoObjectInstanceId InstanceId
        {
            get;
        }
        public string LayerId
        {
            get;
        }
        public Vector2Int Cell
        {
            get;
        }
        public IReadOnlyList<Vector2Int> Footprint
        {
            get;
        }
        public INeoValueReference Info
        {
            get;
        }
        public NeoGeneratedClassValue Object
        {
            get;
        }
        public int Order
        {
            get;
        }

        public bool TryGetObject<TObject>([NotNullWhen(true)] out TObject? obj)
            where TObject : class, INeoValueReference
        {
            obj = Info as TObject;
            return obj != null;
        }

        public TObject? As<TObject>() where TObject : class, INeoValueReference => Info as TObject;
    }

    internal sealed class NeoTileLayerRenderSnapshot
    {
        public NeoTileLayerRenderSnapshot(IReadOnlyList<NeoTileProjection> winners)
        {
            Winners = winners ?? throw new ArgumentNullException(nameof(winners));
        }

        public IReadOnlyList<NeoTileProjection> Winners
        {
            get;
        }
    }

    public class ReadOnlyNeoTileLayerRuntime : IReadOnlyNeoTileLayerRuntime
    {
        public string LayerId
        {
            get;
        }
        public string LayerClassId => LayerId;
        public string? LayerOverrideValueId => null;
        public string? valueId => LayerId;
        public string DisplayName
        {
            get;
        }
        public string ExpectedClassId
        {
            get;
        }
        public string? SortingLayerName
        {
            get;
        }
        public int? SortingOrder
        {
            get;
        }

        protected ReadOnlyNeoTileLayerRuntime(
            string layerId,
            string displayName,
            string expectedClassId,
            string? sortingLayerName = null,
            int? sortingOrder = null)
        {
            LayerId = layerId;
            DisplayName = displayName;
            ExpectedClassId = expectedClassId;
            SortingLayerName = string.IsNullOrWhiteSpace(sortingLayerName)
                ? null
                : sortingLayerName;
            SortingOrder = sortingOrder;
        }

        public IReadOnlyList<NeoGeneratedClassValue> GetTiles() => NeoWorldLayerRuntimeSupport.TileValues(GetTileProjections());
        public NeoGeneratedClassValue? GetTile(Vector2Int cell) => GetTileProjection(cell)?.Tile;
        public NeoGeneratedClassValue? ResolveTile(Vector2Int cell) => GetTile(cell);

        internal virtual IReadOnlyList<NeoTileProjection> GetTileProjections() =>
            Array.Empty<NeoTileProjection>();

        internal virtual NeoTileLayerRenderSnapshot GetRenderSnapshot() =>
            new(GetTileProjections());

        internal virtual IEnumerable<NeoTileProjection> EnumerateRenderTiles(out int cellCount)
        {
            var winners = GetRenderSnapshot().Winners;
            cellCount = winners.Count;
            return winners;
        }

        internal virtual NeoTileProjection? GetTileProjection(Vector2Int cell) => null;

        public virtual IDisposable OnChanged(Action<NeoTileLayerChangedArgs> handler) =>
            new NeoDisposableSubscription(() => { });
    }

    public class ReadOnlyNeoObjectLayerRuntime : IReadOnlyNeoObjectLayerRuntime
    {
        public string LayerId
        {
            get;
        }
        public string LayerClassId => LayerId;
        public string? LayerOverrideValueId => null;
        public string? valueId => LayerId;
        public string DisplayName
        {
            get;
        }
        public string ExpectedClassId
        {
            get;
        }
        public string? SortingLayerName
        {
            get;
        }
        public int? SortingOrder
        {
            get;
        }

        protected ReadOnlyNeoObjectLayerRuntime(
            string layerId,
            string displayName,
            string expectedClassId,
            string? sortingLayerName = null,
            int? sortingOrder = null)
        {
            LayerId = layerId;
            DisplayName = displayName;
            ExpectedClassId = expectedClassId;
            SortingLayerName = string.IsNullOrWhiteSpace(sortingLayerName)
                ? null
                : sortingLayerName;
            SortingOrder = sortingOrder;
        }

        public IReadOnlyList<NeoGeneratedClassValue> GetObjects() => NeoWorldLayerRuntimeSupport.ObjectValues(GetObjectProjections());
        public NeoGeneratedClassValue? GetObject(NeoObjectInstanceId id) => GetObjectProjection(id)?.Object;
        public NeoGeneratedClassValue? GetObject(Vector2Int cell) => GetObjectProjection(cell)?.Object;
        public IReadOnlyList<NeoGeneratedClassValue> GetObjects(Vector2Int cell) => NeoWorldLayerRuntimeSupport.ObjectValues(GetObjectProjections(cell));
        public NeoGeneratedClassValue? ResolveObject(NeoObjectInstanceId id) => GetObject(id);
        public NeoGeneratedClassValue? ResolveObject(Vector2Int cell) => GetObject(cell);
        public IReadOnlyList<NeoGeneratedClassValue> ResolveObjects(Vector2Int cell) => GetObjects(cell);

        internal virtual IReadOnlyList<NeoObjectProjection> GetObjectProjections() =>
            Array.Empty<NeoObjectProjection>();

        internal virtual NeoObjectProjection? GetObjectProjection(NeoObjectInstanceId instanceId) =>
            null;

        internal virtual NeoObjectProjection? GetObjectProjection(Vector2Int cell) =>
            null;

        internal virtual IReadOnlyList<NeoObjectProjection> GetObjectProjections(Vector2Int cell) =>
            Array.Empty<NeoObjectProjection>();

        public virtual IDisposable OnChanged(Action<NeoObjectLayerChangedArgs> handler) =>
            new NeoDisposableSubscription(() => { });
    }

    public class ReadOnlyNeoGeneratedTileLayer<TTile> : ReadOnlyNeoTileLayerRuntime
        where TTile : class, INeoValueReference
    {
        protected readonly NeoReadOnlyTileGridPrimitive primitive;

        protected ReadOnlyNeoGeneratedTileLayer(
            NeoReadOnlyTileGridPrimitive primitive,
            string layerId,
            string displayName,
            string expectedClassId,
            string? sortingLayerName = null,
            int? sortingOrder = null)
            : base(layerId, displayName, expectedClassId, sortingLayerName, sortingOrder)
        {
            this.primitive = primitive ?? throw new ArgumentNullException(nameof(primitive));
        }

        internal override NeoTileProjection? GetTileProjection(Vector2Int cell) =>
            primitive.ResolveTileCached(LayerId, cell, ExpectedClassId);

        public IReadOnlyList<NeoTileCandidate<TTile>> GetCandidates(Vector2Int cell) =>
            primitive.GetTileCandidates<TTile>(LayerId, cell, ExpectedClassId);

        public NeoTileConflict<TTile>? GetConflict(Vector2Int cell) =>
            primitive.GetTileConflict<TTile>(LayerId, cell, ExpectedClassId);

        internal override IReadOnlyList<NeoTileProjection> GetTileProjections() =>
            primitive.GetTileProjections(LayerId, ExpectedClassId);

        internal override NeoTileLayerRenderSnapshot GetRenderSnapshot() =>
            primitive.GetTileLayerRenderSnapshot(LayerId, ExpectedClassId);

        internal override IEnumerable<NeoTileProjection> EnumerateRenderTiles(out int cellCount) =>
            primitive.EnumerateTileProjections(LayerId, out cellCount, ExpectedClassId);

        public override IDisposable OnChanged(Action<NeoTileLayerChangedArgs> handler) =>
            primitive.OnTileLayerChanged(LayerId, handler);
    }

    public class ReadOnlyNeoGeneratedObjectLayer<TObject> : ReadOnlyNeoObjectLayerRuntime
        where TObject : class, INeoValueReference
    {
        protected readonly NeoReadOnlyTileGridPrimitive primitive;

        protected ReadOnlyNeoGeneratedObjectLayer(
            NeoReadOnlyTileGridPrimitive primitive,
            string layerId,
            string displayName,
            string expectedClassId,
            string? sortingLayerName = null,
            int? sortingOrder = null)
            : base(layerId, displayName, expectedClassId, sortingLayerName, sortingOrder)
        {
            this.primitive = primitive ?? throw new ArgumentNullException(nameof(primitive));
        }

        internal override IReadOnlyList<NeoObjectProjection> GetObjectProjections() =>
            primitive.GetObjectProjections(LayerId, ExpectedClassId);

        internal override NeoObjectProjection? GetObjectProjection(NeoObjectInstanceId instanceId) =>
            primitive.ResolveObjectInstance(LayerId, instanceId, ExpectedClassId);

        internal override NeoObjectProjection? GetObjectProjection(Vector2Int cell) =>
            primitive.ResolveObjectAtCellCached(LayerId, cell, ExpectedClassId);

        internal override IReadOnlyList<NeoObjectProjection> GetObjectProjections(Vector2Int cell) =>
            primitive.ResolveObjectsAtCellCached(LayerId, cell, ExpectedClassId);

        public override IDisposable OnChanged(Action<NeoObjectLayerChangedArgs> handler) =>
            primitive.OnObjectLayerChanged(LayerId, handler);
    }

    /// <summary>
    /// A placed tile row joined to its layer link's "Tiles" list via
    /// <see cref="MemberValue.containerId"/>, or a tile composed from an
    /// object-carried tile layer link (stamp/prefab), projected to grid space.
    /// </summary>
    internal sealed class NeoTilePlacementRecord
    {
        internal NeoTileRange? ViewRange;
        internal NeoClient? PendingCell;
        internal NeoTileProjection? Projection;
        internal long ProjectionRevision;
        public NeoTilePlacementRecord(
            string instanceId,
            string placementValueId,
            Vector2Int cell,
            string assetClassId,
            NeoValueOwnership? ownership,
            int order,
            string sourceTileLayerLinkId,
            string? sourceObjectInstanceId,
            double updatedAtMs,
            string? cellValueId)
        {
            InstanceId = instanceId;
            PlacementValueId = placementValueId;
            Cell = cell;
            AssetClassId = assetClassId;
            Ownership = ownership;
            Order = order;
            SourceTileLayerLinkId = sourceTileLayerLinkId;
            SourceObjectInstanceId = sourceObjectInstanceId;
            UpdatedAtMs = updatedAtMs;
            CellValueId = cellValueId;
        }

        public string InstanceId
        {
            get;
        }
        public string PlacementValueId
        {
            get;
        }
        public Vector2Int Cell
        {
            get;
        }
        public string AssetClassId
        {
            get;
        }
        public NeoValueOwnership? Ownership
        {
            get;
        }
        public int Order
        {
            get;
        }
        public string SourceTileLayerLinkId
        {
            get;
        }
        public string? SourceObjectInstanceId
        {
            get;
        }
        public double UpdatedAtMs
        {
            get;
        }
        public string? CellValueId
        {
            get; internal set;
        }
        public bool IsObjectCarried => SourceObjectInstanceId is not null;

        /// <summary>
        /// The placement row's inferred member under <see cref="assetMemberSchema"/>.
        /// A change to the rows the record was read from rebuilds it, so only
        /// a schema change can move the member.
        /// </summary>
        internal ClassMember? assetMember;
        internal object? assetMemberSchema;
        /// <summary>The placement row's value node; its own liveness guards it.</summary>
        internal NeoValueNode? assetNode;
    }

    /// <summary>
    /// One resolved placed object: an object value joined to its object layer
    /// link's unordered "Objects" list via <see cref="MemberValue.containerId"/>,
    /// with its footprint translated from the record's authored PlacementTiles.
    /// </summary>
    internal readonly struct NeoObjectPlacementRecord
    {
        internal readonly HashSet<string>? placementDependencies;
        public NeoObjectPlacementRecord(
            string instanceId,
            Vector2Int cell,
            IReadOnlyList<Vector2Int> footprint,
            int order,
            string assetClassId,
            string? assetValueId,
            NeoValueOwnership? ownership,
            string? sourceLayerLinkId = null,
            string? parentObjectId = null, HashSet<string>? dependencies = null)
        {
            placementDependencies = dependencies;
            SourceLayerLinkId = sourceLayerLinkId;
            ParentObjectId = parentObjectId;
            InstanceId = instanceId;
            Cell = cell;
            Footprint = footprint;
            Order = order;
            AssetClassId = assetClassId;
            AssetValueId = assetValueId;
            Ownership = ownership;
        }

        public string InstanceId
        {
            get;
        }
        public Vector2Int Cell
        {
            get;
        }
        public IReadOnlyList<Vector2Int> Footprint
        {
            get;
        }
        // Only ordered lookups guarantee a dense rank. ObjectPlacement and
        // PlacementsAt skip rank refresh and may carry a pre-edit order.
        public int Order
        {
            get;
        }
        public string AssetClassId
        {
            get;
        }
        public string? AssetValueId
        {
            get;
        }
        public NeoValueOwnership? Ownership
        {
            get;
        }

        internal string? SourceLayerLinkId
        {
            get;
        }
        internal string? ParentObjectId
        {
            get;
        }
    }

    /// <summary>One grid-child layer link (TileLayerLink or ObjectLayerLink).</summary>
    internal sealed class NeoGridLayerLinkModel
    {
        public NeoGridLayerLinkModel(
            string linkValueId,
            string linkClassId,
            string layerId,
            string? layerOverrideValueId,
            string listValueId,
            bool isTileLink)
        {
            LinkValueId = linkValueId;
            LinkClassId = linkClassId;
            LayerId = layerId;
            LayerOverrideValueId = layerOverrideValueId;
            ListValueId = listValueId;
            IsTileLink = isTileLink;
        }

        // The placement graph owns a link for the lifetime of its list slot.
        // Cache the declaration only. The effective store can still change.
        internal NeoMemberListWritable? PlacedObjects;
        internal NeoMemberListWritable? CurrentObjects =>
            PlacedObjects is { isDisposed: false, ownership: NeoValueOwnership.Save } list && list.value?.id == ListValueId ? list : null;
        internal ListMember? Collection;
        private (object schema, string grid, string type) admitted;

        // Layer membership comes from loaded declarations. A link can see
        // many instances of the same class before the schema changes.
        internal bool Admits(NeoClient client, string grid, string type)
        {
            if (ReferenceEquals(client.SchemaResolution, admitted.schema) && admitted.grid == grid && admitted.type == type)
                return true;
            if (!client.InternalRecordRelations.HasTarget(InternalRecordRelationKinds.WorldGridObjectImport, grid, type) ||
                !client.InternalRecordRelations.HasTarget(InternalRecordRelationKinds.WorldObjectCompatibleLayer, type, LayerId))
                return false;
            admitted = (client.SchemaResolution, grid, type);
            return true;
        }

        public string LinkValueId
        {
            get;
        }
        public string LinkClassId
        {
            get;
        }
        public string LayerId
        {
            get;
        }
        public string? LayerOverrideValueId
        {
            get;
        }
        /// <summary>The containment list VALUE id ("Tiles" / "Objects").</summary>
        public string ListValueId
        {
            get;
        }
        public bool IsTileLink
        {
            get;
        }
    }

    public partial class NeoReadOnlyTileGridPrimitive
    {
        protected readonly NeoClient client;
        protected static readonly IReadOnlyDictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory> EmptyReadOnlyFactories =
            new Dictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>();
        protected static readonly IReadOnlyDictionary<string, NeoGeneratedTypesSupport.WritableClassFactory> EmptyWritableFactories =
            new Dictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>();
        protected static readonly IReadOnlyDictionary<Type, string> EmptyClassIdsByType =
            new Dictionary<Type, string>();
        private readonly IReadOnlyDictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory> readOnlyFactories;
        protected readonly IReadOnlyDictionary<string, NeoGeneratedTypesSupport.WritableClassFactory> writableFactories;
        private readonly IReadOnlyDictionary<Type, string> classIdsByType;
        protected readonly string bindingInstanceId = Guid.NewGuid().ToString("N");
        private NeoTileGridLookupCache? lookupCache;
        // The partition epoch the last ensure saw. While it stands, the
        // grid's partition stays as ensured.
        private int ensuredPartitionEpoch = -1;

        private static readonly string[] ChildrenKeyCandidates = { "Children" };
        private static readonly string[] TilesKeyCandidates = { "Tiles" };
        private static readonly string[] ObjectsKeyCandidates = { "Objects" };
        private static readonly string[] CellKeyCandidates = { "Cell" };
        private static readonly string[] PositionKeyCandidates = { "Position" };
        private static readonly string[] PlacementTilesKeyCandidates = { "PlacementTiles" };
        private static readonly string[] EnabledKeyCandidates = { "Enabled" };
        /// <summary>How deep composition walks go; the renderer and carried-link flattening share it.</summary>
        internal const int MaxCompositionDepth = 32;

        protected NeoReadOnlyTileGridPrimitive(
            NeoClient client,
            string gridValueId,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>? readOnlyFactories = null,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>? writableFactories = null,
            IReadOnlyDictionary<Type, string>? classIdsByType = null)
        {
            this.client = client ?? throw new ArgumentNullException(nameof(client));
            GridValueId = gridValueId ?? throw new ArgumentNullException(nameof(gridValueId));
            this.readOnlyFactories = readOnlyFactories ?? EmptyReadOnlyFactories;
            this.writableFactories = writableFactories ?? EmptyWritableFactories;
            this.classIdsByType = classIdsByType ?? EmptyClassIdsByType;
            client.RegisterGeneratedClassFactories(
                this.readOnlyFactories,
                this.writableFactories);
        }

        internal NeoTileGridPrimitive ForTileLifecycle(NeoValueOwnership store) =>
            this is NeoTileGridPrimitive writable && writable.WriteOwnership == store ? writable :
            store == NeoValueOwnership.Session
                ? NeoTileGridPrimitive.ResolveForSession(client, GridValueId, readOnlyFactories, writableFactories, classIdsByType)
                : NeoTileGridPrimitive.ResolveForSave(client, GridValueId, readOnlyFactories, writableFactories, classIdsByType);

        public void RegisterScriptContent(INeoTileGridContent content) => client.ScriptGridQueries.RegisterContent(content, GridValueId);

        public string GridValueId
        {
            get;
        }
        public NeoTileGridRenderer? Renderer
        {
            get; internal set;
        }
        internal NeoClient Client => client;

        internal NeoTileGridLookupCache LookupCache
        {
            get
            {
                EnsureContentLoaded();
                return lookupCache ??= client.GetGridLookupCache(GridValueId);
            }
        }

        /// <summary>
        /// Loads this grid's partition before its placements are read. A
        /// primitive reads none until queried, and outlives an explicit
        /// unload, so each query asks again once the partitions change.
        /// </summary>
        private void EnsureContentLoaded()
        {
            if (client.ValuePartitionEpoch == ensuredPartitionEpoch)
                return;
            if (client.IsWorldPartitionUnloaded(GridValueId))
                client.LoadValuePartition(NeoClient.MakeWorldPartitionKey(GridValueId));
            ensuredPartitionEpoch = client.ValuePartitionEpoch;
        }

        public IDisposable OnChanged(Action<NeoTileGridChangedArgs> handler)
        {
            if (handler is null)
                throw new ArgumentNullException(nameof(handler));
            var tileLayerIds = new HashSet<string>(ResolveTileLayerIds());
            var objectLayerIds = new HashSet<string>(ResolveObjectLayerIds());
            if (client.ResolveValueRow(GridValueId) is ObjectMemberValue { classId: { } gridClassId } grid)
            {
                tileLayerIds.UnionWith(client.InternalRecordRelations.ResolveTargetIds(
                    InternalRecordRelationKinds.WorldGridTileLayer, gridClassId));
                objectLayerIds.UnionWith(client.InternalRecordRelations.ResolveTargetIds(
                    InternalRecordRelationKinds.WorldGridObjectLayer, gridClassId));
            }
            foreach (string layerId in tileLayerIds)
                LookupCache.TileRecords(layerId);
            foreach (string layerId in objectLayerIds)
                LookupCache.ObjectRecords(layerId);
            return SubscribeChanged(handler);
        }

        private IDisposable SubscribeChanged(Action<NeoTileGridChangedArgs> handler)
        {
            return LookupCache.Subscribe(handler);
        }

        internal IDisposable OnTileLayerChanged(
            string layerId,
            Action<NeoTileLayerChangedArgs> handler)
        {
            if (handler is null)
                throw new ArgumentNullException(nameof(handler));
            LookupCache.TileRecords(layerId);
            void Handle(NeoTileGridChangedArgs args)
            {
                foreach (var layer in args.TileLayers)
                {
                    if (layer.LayerId == layerId)
                    {
                        handler(layer);
                    }
                }
            }
            return SubscribeChanged(Handle);
        }

        internal IDisposable OnObjectLayerChanged(
            string layerId,
            Action<NeoObjectLayerChangedArgs> handler)
        {
            if (handler is null)
                throw new ArgumentNullException(nameof(handler));
            LookupCache.ObjectRecords(layerId);
            void Handle(NeoTileGridChangedArgs args)
            {
                foreach (var layer in args.ObjectLayers)
                {
                    if (layer.LayerId == layerId)
                    {
                        handler(layer);
                    }
                }
            }
            return SubscribeChanged(Handle);
        }

        internal void NotifyTileLayerChanged(
            string layerId,
            IReadOnlyList<Vector2Int> cellsToClear,
            IReadOnlyList<Vector2Int> cellsToSetOrRefresh,
            NeoTileGridChangeSourceKind sourceKind,
            string? sourceId,
            NeoChangeSource source = NeoChangeSource.Local)
        {
            if (string.IsNullOrEmpty(layerId))
                return;
            NotifyChanged(new NeoTileGridChangedArgs(
                GridValueId,
                new[]
                {
                    new NeoTileLayerChangedArgs(
                        layerId,
                        cellsToClear,
                        cellsToSetOrRefresh,
                        sourceKind,
                        sourceId),
                },
                Array.Empty<NeoObjectLayerChangedArgs>(),
                source));
        }

        internal void NotifyObjectLayerChanged(
            string layerId,
            IReadOnlyList<NeoObjectInstanceId> removedInstances,
            IReadOnlyList<NeoObjectInstanceId> addedOrChangedInstances,
            IReadOnlyList<Vector2Int> changedCells,
            NeoTileGridChangeSourceKind sourceKind,
            string? sourceId,
            NeoChangeSource source = NeoChangeSource.Local)
        {
            if (string.IsNullOrEmpty(layerId))
                return;
            NotifyChanged(new NeoTileGridChangedArgs(
                GridValueId,
                Array.Empty<NeoTileLayerChangedArgs>(),
                new[]
                {
                    new NeoObjectLayerChangedArgs(
                        layerId,
                        removedInstances,
                        addedOrChangedInstances,
                        changedCells,
                        sourceKind,
                        sourceId),
                },
                source));
        }

        internal void NotifyChanged(NeoTileGridChangedArgs args)
        {
            LookupCache.Apply(args);
            NotifyDataChanged(args);
        }

        internal void NotifyDataChanged(NeoTileGridChangedArgs args)
        {
            LookupCache.NotifyChanged(args);
        }

        public static NeoReadOnlyTileGridPrimitive Resolve(NeoClient client, string gridValueId)
        {
            return Resolve(client, gridValueId, EmptyReadOnlyFactories, EmptyWritableFactories);
        }

        public static NeoReadOnlyTileGridPrimitive Resolve(
            NeoClient client,
            string gridValueId,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory> readOnlyFactories,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.WritableClassFactory> writableFactories)
        {
            return Resolve(
                client,
                gridValueId,
                readOnlyFactories,
                writableFactories,
                EmptyClassIdsByType);
        }

        public static NeoReadOnlyTileGridPrimitive Resolve(
            NeoClient client,
            string gridValueId,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory> readOnlyFactories,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.WritableClassFactory> writableFactories,
            IReadOnlyDictionary<Type, string> classIdsByType)
        {
            if (client is null)
                throw new ArgumentNullException(nameof(client));
            return new NeoReadOnlyTileGridPrimitive(
                client,
                gridValueId,
                readOnlyFactories,
                writableFactories,
                classIdsByType);
        }

        public TLayer BindReadOnlyTileLayer<TLayer>(
            string layerClassId,
            IReadOnlyCollection<string> importedClassIds,
            NeoValueOwnership storageOwnership = NeoValueOwnership.Asset)
            where TLayer : class
        {
            string? layerOverrideValueId = ResolveLayerOverrideValueId(
                layerClassId,
                isTileLayer: true);
            object value = CreateReadOnlyLayerValue(
                layerClassId,
                layerOverrideValueId,
                $"__neo_grid_tile_layer_ro:{bindingInstanceId}:{GridValueId}:{layerClassId}:{storageOwnership}", storageOwnership);
            if (value is not TLayer typed || value is not NeoGeneratedTileLayerValue layer)
            {
                throw new InvalidOperationException(
                    $"Generated class '{layerClassId}' is not the requested authored tile layer '{NeoDiagnostic.NameOf(typeof(TLayer))}'.");
            }
            layer.BindGridLayer(new NeoTileLayerBinding(
                this,
                layerClassId,
                layerOverrideValueId,
                importedClassIds));
            return typed;
        }

        public TLayer BindReadOnlyObjectLayer<TLayer>(
            string layerClassId,
            IReadOnlyCollection<string> importedClassIds,
            NeoValueOwnership storageOwnership = NeoValueOwnership.Asset)
            where TLayer : class
        {
            string? layerOverrideValueId = ResolveLayerOverrideValueId(
                layerClassId,
                isTileLayer: false);
            object value = CreateReadOnlyLayerValue(
                layerClassId,
                layerOverrideValueId,
                $"__neo_grid_object_layer_ro:{bindingInstanceId}:{GridValueId}:{layerClassId}:{storageOwnership}", storageOwnership);
            if (value is not TLayer typed || value is not NeoGeneratedObjectLayerValue layer)
            {
                throw new InvalidOperationException(
                    $"Generated class '{layerClassId}' is not the requested authored object layer '{NeoDiagnostic.NameOf(typeof(TLayer))}'.");
            }
            layer.BindGridLayer(new NeoObjectLayerBinding(
                this,
                layerClassId,
                layerOverrideValueId,
                importedClassIds));
            return typed;
        }

        private object CreateReadOnlyLayerValue(
            string classId,
            string? overrideValueId,
            string memberId,
            NeoValueOwnership storageOwnership)
        {
            if (!readOnlyFactories.TryGetValue(classId, out var factory))
            {
                throw new InvalidOperationException(
                    $"No generated read-only factory exists for layer class '{classId}'. Regenerate the project's C# types.");
            }
            var node = new NeoMemberClass(
                client,
                CreateClassDefaultMember(classId, memberId),
                overrideValueId, storageOwnership);
            object value = factory(client, node);
            if (overrideValueId is null && value is NeoGeneratedClassValue generated)
            {
                generated.MarkClassDefaultReference();
            }
            return value;
        }

        protected string? ResolveLayerOverrideValueId(
            string layerClassId,
            bool isTileLayer)
        {
            NeoGridLayerLinkModel? overrideOwner = null;
            bool linked = false;
            var links = CandidateLinksForLayer(layerClassId, isTileLayer);
            for (int i = 0; i < links.Count; i++)
            {
                var link = links[i];
                if (link.IsTileLink != isTileLayer || link.LayerId != layerClassId)
                    continue;
                linked = true;
                if (link.LayerOverrideValueId is null)
                    continue;
                if (overrideOwner is not null)
                {
                    throw new InvalidOperationException(
                        $"Grid '{GridValueId}' has multiple override-owning links for layer class '{layerClassId}'. Source links may share a layer target, but at most one may define layerOverrideValueId.");
                }
                overrideOwner = link;
            }
            // A grid declares its layers through record relations; linking one
            // is what gives it content to hold. A declared layer nothing links
            // — the object layer every grid is seeded with, or one the author
            // has not placed anything on yet — is empty, not broken, and binds
            // to its class defaults like any link that owns no override. Writes
            // still refuse it, through `tile-grid-layer-link-missing`, which
            // names what is actually absent.
            //
            // A layer the grid does not declare AT ALL is the other mistake,
            // and it stays refused here: no link names it and no relation
            // reaches it, so nothing downstream would ever catch it.
            if (!linked && !DeclaresLayer(layerClassId, isTileLayer))
            {
                throw new InvalidOperationException(
                    $"Grid '{GridValueId}' does not declare layer class '{layerClassId}'.");
            }
            return overrideOwner?.LayerOverrideValueId;
        }

        /// <summary>
        /// Whether the grid's class declares <paramref name="layerClassId"/>
        /// through its effective grid-layer relations, which is what codegen
        /// emits a <c>BindWritable*Layer</c> overload for.
        /// </summary>
        private bool DeclaresLayer(string layerClassId, bool isTileLayer)
        {
            if (client.ResolveValueRow(GridValueId) is not ObjectMemberValue gridRow)
                return false;
            string? gridClassId = NeoGeneratedTypesSupport.ResolveClassValueClassId(client, GridValueId, gridRow);
            if (gridClassId is null)
                return false;
            string relationKind = isTileLayer
                ? InternalRecordRelationKinds.WorldGridTileLayer
                : InternalRecordRelationKinds.WorldGridObjectLayer;
            foreach (string declared in
                     client.InternalRecordRelations.ResolveTargetIds(
                         relationKind,
                         gridClassId))
            {
                if (string.Equals(declared, layerClassId, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        // A committed placement graph already resolved every direct link in
        // authored order. Candidate writes and dependency captures need live reads.
        private IReadOnlyList<NeoGridLayerLinkModel> CandidateLinksForLayer(string layerId, bool tile)
        {
            if (client.UnobservedPlacementGraph(GridValueId) is { } graph)
                return graph.DirectLinks.TryGetValue((layerId, tile), out var links)
                    ? links : Array.Empty<NeoGridLayerLinkModel>();
            return ResolveGridLinks(null);
        }

        private protected NeoGridLayerLinkModel? ResolveDirectWriteTargetLink(
            string layerClassId,
            bool isTileLayer,
            NeoValueOwnership? writeOwnership,
            out bool ambiguous)
        {
            ambiguous = false;
            NeoGridLayerLinkModel? onlyMatch = null;
            NeoGridLayerLinkModel? overrideOwner = null;
            NeoGridLayerLinkModel? tileOverlaySource = null;
            int matches = 0;
            var links = CandidateLinksForLayer(layerClassId, isTileLayer);
            for (int i = 0; i < links.Count; i++)
            {
                var link = links[i];
                if (link.IsTileLink != isTileLayer || link.LayerId != layerClassId)
                    continue;
                NeoValueOwnership? declared = ResolveCollectionOwnership(link);
                bool collectionHasStorage = declared is not null;
                if (declared is null && client.TryResolveSchemaClassAllowedOwnership(link.LinkClassId, out var classOwnership))
                    declared = classOwnership;
                if (declared is not null && (declared == NeoValueOwnership.Asset || (writeOwnership is not null && declared != writeOwnership)))
                {
                    // Tile placements are separate overlay rows; an immutable
                    // source still supports them when no writable link exists.
                    // Object adoption, in contrast, mutates the owning list.
                    if (isTileLayer && !collectionHasStorage && declared == NeoValueOwnership.Asset)
                        tileOverlaySource ??= link;
                    continue;
                }
                matches += 1;
                onlyMatch ??= link;
                if (link.LayerOverrideValueId is null)
                    continue;
                if (overrideOwner is not null)
                {
                    ambiguous = true;
                    return null;
                }
                overrideOwner = link;
            }
            if (matches <= 1)
                return onlyMatch ?? tileOverlaySource;
            if (overrideOwner is not null)
                return overrideOwner;
            // Children order is authored order, so the first direct link is
            // the canonical write target while later links remain additional
            // aggregated sources (for example Hello World's BlockedPath).
            return onlyMatch;
        }

        internal NeoPlacementOutcome TryPlaceConstructedLayerEntry(string layerId, Vector2Int cell, NeoPlacementEntry entry, bool tile,
            NeoValueOwnership? overlayOwnership = null, NeoScript.NSGetterEvaluator.Context? aliasContext = null)
        {
            var target = ResolveDirectWriteTargetLink(layerId, tile, null, out bool ambiguous);
            if (target is null)
                return NeoPlacementOutcome.Error(ambiguous ? "tile-grid-layer-link-ambiguous" : "tile-grid-layer-link-missing",
                    $"Grid '{GridValueId}' requires an unambiguous direct link for layer '{layerId}'.");
            if (!tile && entry.Local is { } local && aliasContext is not null)
            {
                var cache = LookupCache;
                if (cache.Lifecycle is null && target.CurrentObjects is { } list &&
                    list.IsUnordered && list.value is { value.Length: 0 } links &&
                    client.ChildOwnership(list.EntryMember, list.ownership) == list.ownership &&
                    client.ResolveValueRow(GridValueId)?.classId is { } gridClass && target.Admits(client, gridClass, local.plan.classId) &&
                    client.PlaceInline(cache, layerId, list, links, local, cell, aliasContext))
                    return NeoPlacementOutcome.Success();
            }
            var link = ResolveGeneratedClassValue(target.LinkValueId)
                ?? throw new NeoScript.NSGetterRuntimeError("Layer placement requires a class value with an identity.");
            NeoValueOwnership? overlay = null;
            if (tile)
            {
                var ownership = ResolveCollectionOwnership(target)
                    ?? (client.TryResolveSchemaClassAllowedOwnership(target.LinkClassId, out var declared) ? declared : NeoValueOwnership.Save);
                if (ownership == NeoValueOwnership.Asset)
                    overlay = overlayOwnership ?? (this is NeoTileGridPrimitive writable ? writable.WriteOwnership : NeoValueOwnership.Save);
            }
            var outcome = client.TryPlaceLayerEntry(link, cell, entry, tile, overlay, aliasContext: aliasContext);
            if (outcome.Ok && !tile && entry.Local != null)
                target.PlacedObjects = link.WritableBackingNode.Get<NeoMemberList>("Objects") as NeoMemberListWritable;
            return outcome;
        }

        internal string ResolveGeneratedClassId(Type generatedType)
        {
            if (generatedType is null)
                throw new ArgumentNullException(nameof(generatedType));
            if (classIdsByType.TryGetValue(generatedType, out var classId))
                return classId;
            throw new InvalidOperationException(
                $"Generated Neo type '{NeoDiagnostic.FullNameOf(generatedType)}' has no class metadata. Regenerate the project's C# types.");
        }

        internal NeoGeneratedClassValue? ResolveGeneratedClassDefault(string classId)
        {
            if (string.IsNullOrEmpty(classId))
                return null;
            return NeoGeneratedTypesSupport.CreateReadOnlyClassDefault(
                client,
                classId,
                readOnlyFactories);
        }

        internal static ClassMember CreateClassDefaultMember(string classId, string memberId)
        {
            NeoTimestamp now = NeoTimestamp.Now();
            return new ClassMember
            {
                id = memberId,
                name = "ClassDefault",
                useDeclarationDefaults = true,
                kind = MemberKind.Class,
                DeclaredClassId = classId,
                defaultValue = new ObjectMemberValueBase
                {
                    classId = classId,
                    value = new Dictionary<string, string>(),
                },
                createdAt = now,
                updatedAt = now,
            };
        }

        // -------------------------------------------------------------------
        // Tile queries (values-backed spatial index; O(1) per cell once the
        // per-layer index is built).
        // -------------------------------------------------------------------

        public virtual TTile? GetTile<TTile>(
            string layerId,
            Vector2Int cell,
            string expectedTileFamilyClassId)
            where TTile : class, INeoValueReference
        {
            if (LookupCache.TileRanges(layerId) is { } ranges && !ranges.Contested(cell))
                return ResolveDisjointTile(ranges, layerId, cell, expectedTileFamilyClassId)?.Tile as TTile;
            var candidates = LookupCache.TileCandidatesAt(layerId, cell);
            for (int i = candidates.Count - 1; i >= 0; i--)
            {
                var tile = ResolvePlacementAsset<TTile>(candidates[i], expectedTileFamilyClassId);
                if (tile is not null)
                    return tile;
            }
            return null;
        }

        public virtual IReadOnlyList<NeoTileCandidate<TTile>> GetTileCandidates<TTile>(
            string layerId,
            Vector2Int cell,
            string expectedTileFamilyClassId)
            where TTile : class, INeoValueReference
        {
            var candidates = new List<NeoTileCandidate<TTile>>();
            foreach (var record in LookupCache.TileCandidatesAt(layerId, cell))
            {
                TTile? tile = ResolvePlacementAsset<TTile>(
                    record,
                    expectedTileFamilyClassId);
                if (tile is null)
                    continue;
                candidates.Add(new NeoTileCandidate<TTile>(
                    record.InstanceId,
                    record.Cell,
                    tile,
                    record.Order,
                    NeoTileOutputSourceKind.TileLayerLink,
                    record.SourceObjectInstanceId,
                    record.SourceTileLayerLinkId));
            }
            return candidates;
        }

        public virtual NeoTileConflict<TTile>? GetTileConflict<TTile>(
            string layerId,
            Vector2Int cell,
            string expectedTileFamilyClassId)
            where TTile : class, INeoValueReference
        {
            var candidates = GetTileCandidates<TTile>(
                layerId,
                cell,
                expectedTileFamilyClassId);
            return candidates.Count <= 1
                ? null
                : new NeoTileConflict<TTile>(layerId, cell, candidates);
        }

        internal virtual IReadOnlyList<NeoTileProjection> GetTileProjections(
            string layerId,
            string expectedTileFamilyClassId = "")
        {
            if (LookupCache.RangeCells(layerId) is { } positions)
            {
                var logical = new List<NeoTileProjection>(positions.Count);
                foreach (var position in positions)
                    if (ResolveTile(layerId, position, expectedTileFamilyClassId) is { } projection)
                        logical.Add(projection);
                return logical;
            }
            var tiles = EnumerateTileProjections(layerId, out int cellCount, expectedTileFamilyClassId);
            var winners = new List<NeoTileProjection>(cellCount);
            winners.AddRange(tiles);
            return winners;
        }

        internal IEnumerable<Vector2Int>? RenderRangeCells(string layerId, out int cellCount)
        {
            if (LookupCache.TileRanges(layerId) is { Exclusive: true, Items.Count: 1 } single)
            {
                var range = single.Items[0];
                cellCount = range.State.Count(range.Width, range.Height);
                return range.Cells();
            }
            var positions = LookupCache.RangeCells(layerId);
            cellCount = positions?.Count ?? 0;
            return positions;
        }

        // Keep generated values lazy so the frame budget covers hydration.
        internal IEnumerable<NeoTileProjection> EnumerateTileProjections(
            string layerId, out int cellCount, string expectedTileFamilyClassId = "")
        {
            if (RenderRangeCells(layerId, out cellCount) is { } positions)
                return RenderCells(positions);
            IEnumerable<NeoTileProjection> RenderCells(IEnumerable<Vector2Int> positions)
            {
                foreach (var p in positions)
                    if (RenderProjection(layerId, p, expectedTileFamilyClassId) is { } projection)
                        yield return projection;
            }
            var cells = LookupCache.TileCandidatesInCellOrder(layerId);
            cellCount = cells.Count;
            return Enumerate();

            IEnumerable<NeoTileProjection> Enumerate()
            {
                // Movement can mutate candidate lists between frames. A lone
                // record is immutable, so only conflicts need a separate copy.
                var snapshot = new (NeoTilePlacementRecord? Single, NeoTilePlacementRecord[]? Candidates)[cells.Count];
                for (int i = 0; i < cells.Count; i++)
                {
                    var candidates = cells[i];
                    if (candidates.Count == 1)
                        snapshot[i].Single = candidates[0];
                    else
                        snapshot[i].Candidates = candidates.ToArray();
                }

                foreach (var cell in snapshot)
                {
                    var winner = cell.Single != null
                        ? ResolveRecord(layerId, cell.Single, expectedTileFamilyClassId)
                        : ResolveWinner(layerId, cell.Candidates!, expectedTileFamilyClassId);
                    if (winner is not null)
                        yield return winner;
                }
            }
        }

        internal IReadOnlyList<NeoGeneratedClassValue> GetTileValues(
            string layerId, string expectedTileFamilyClassId = "")
        {
            if (LookupCache.TileRanges(layerId) is { Exclusive: true, Items.Count: 1 } ranges)
            {
                var range = ranges.Items[0];
                var result = new List<NeoGeneratedClassValue>(range.State.Count(range.Width, range.Height));
                foreach (var cell in range.Cells())
                    if (ResolveTile(layerId, cell, expectedTileFamilyClassId) is { } item)
                        result.Add(item.Tile);
                return result;
            }
            if (LookupCache.RangeCells(layerId) is { } positions)
            {
                var result = new List<NeoGeneratedClassValue>(positions.Count);
                foreach (var cell in positions)
                    if (ResolveTile(layerId, cell, expectedTileFamilyClassId) is { } item)
                        result.Add(item.Tile);
                return result;
            }
            var cells = LookupCache.TileCandidatesInCellOrder(layerId);
            var values = new List<NeoGeneratedClassValue>(cells.Count);
            foreach (var candidates in cells)
                for (int i = candidates.Count - 1; i >= 0; i--)
                {
                    var value = ResolvePlacementAsset<NeoGeneratedClassValue>(
                        candidates[i], expectedTileFamilyClassId);
                    if (value is null)
                        continue;
                    values.Add(value);
                    break;
                }
            return values;
        }

        internal virtual NeoTileLayerRenderSnapshot GetTileLayerRenderSnapshot(
            string layerId,
            string expectedTileFamilyClassId = "") =>
            new(GetTileProjections(layerId, expectedTileFamilyClassId));

        internal virtual NeoTileProjection? ResolveTile(
            string layerId,
            Vector2Int cell,
            string expectedTileFamilyClassId = "")
        {
            if (LookupCache.TileRanges(layerId) is { } ranges && !ranges.Contested(cell))
                return ResolveDisjointTile(ranges, layerId, cell, expectedTileFamilyClassId);
            return ResolveWinner(
                layerId,
                LookupCache.TileCandidatesAt(layerId, cell),
                expectedTileFamilyClassId);
        }

        private NeoTileProjection? ResolveDisjointTile(NeoTileGridLookupCache.RangeIndex ranges, string layerId, Vector2Int cell, string expectedTileFamilyClassId)
        {
            var winner = ranges.SingleAt(cell, out var type);
            if (winner == null)
                return ranges.Exclusive ? null : ResolveWinner(layerId, LookupCache.TileCandidatesAt(layerId, cell), expectedTileFamilyClassId);
            if (!client.ReadsUnobserved)
                return ResolveRecord(layerId, client.TileView(winner, cell), expectedTileFamilyClassId);
            ref var slot = ref winner.ViewSlot(cell);
            if (slot is { Projection: { } projection } record && record.ProjectionRevision == client.NodeRevision &&
                ReferenceEquals(record.ViewRange, winner) && record.AssetClassId == type &&
                ClassExtendsClass(record.AssetClassId, expectedTileFamilyClassId))
            {
                return projection;
            }
            var current = client.TileView(winner, cell);
            var result = ResolveRecord(layerId, current, expectedTileFamilyClassId);
            if (result != null)
            {
                slot = current;
                current.ProjectionRevision = client.NodeRevision;
            }
            return result;
        }

        internal NeoTileProjection? ResolveTileCached(
            string layerId,
            Vector2Int cell,
            string expectedTileFamilyClassId = "")
        {
            return ResolveTile(layerId, cell, expectedTileFamilyClassId);
        }

        private NeoTileProjection? ResolveWinner(
            string layerId,
            IReadOnlyList<NeoTilePlacementRecord> cellCandidates,
            string expectedTileFamilyClassId)
        {
            // Candidates are stored loser→winner; the last resolvable record
            // (conflict tiebreak: updatedAt desc, id asc) wins the cell.
            for (int index = cellCandidates.Count - 1; index >= 0; index -= 1)
            {
                var resolved = ResolveRecord(layerId, cellCandidates[index], expectedTileFamilyClassId);
                if (resolved is not null)
                    return resolved;
            }
            return null;
        }

        private NeoTileProjection? ResolveRecord(
            string layerId,
            NeoTilePlacementRecord record,
            string expectedTileFamilyClassId)
        {
            var tile = ResolvePlacementAsset<NeoGeneratedClassValue>(
                record,
                expectedTileFamilyClassId);
            if (tile is null)
                return null;
            if (record.Projection is { } cached && ReferenceEquals(cached.Tile, tile))
                return cached;
            return record.Projection = new NeoTileProjection(
                record.InstanceId,
                layerId,
                record.Cell,
                tile,
                record.Order,
                NeoTileOutputSourceKind.TileLayerLink,
                record.SourceObjectInstanceId,
                record.SourceTileLayerLinkId);
        }

        private TGenerated? ResolvePlacementAsset<TGenerated>(
            NeoTilePlacementRecord record,
            string expectedFamilyClassId)
            where TGenerated : class, INeoValueReference
        {
            if (!ClassExtendsClass(record.AssetClassId, expectedFamilyClassId))
                return null;
            object? resolved;
            if (client.InfersCommittedParents)
            {
                if (!ReferenceEquals(record.assetMemberSchema, client.SchemaResolution))
                {
                    record.assetMember = null;
                    record.assetMemberSchema = client.SchemaResolution;
                }
                resolved = NeoGeneratedTypesSupport.ResolveClassValue(
                    client,
                    record.PlacementValueId,
                    readOnlyFactories,
                    writableFactories,
                    record.Ownership,
                    ref record.assetMember,
                    ref record.assetNode);
            }
            else
            {
                resolved = NeoGeneratedTypesSupport.ResolveClassValue(
                    client,
                    record.PlacementValueId,
                    readOnlyFactories,
                    writableFactories,
                    record.Ownership);
            }
            if (resolved is not NeoGeneratedClassValue generated
                || !ClassExtendsClass(generated.classId ?? record.AssetClassId, record.AssetClassId))
            {
                return null;
            }
            return resolved as TGenerated;
        }

        // -------------------------------------------------------------------
        // Object queries.
        // -------------------------------------------------------------------

        public virtual TObject? GetObject<TObject>(
            string layerId,
            Vector2Int cell,
            string expectedObjectFamilyClassId)
            where TObject : class, INeoValueReference
        {
            var candidates = LookupCache.ObjectCandidatesAt(layerId, cell);
            for (int i = candidates.Count - 1; i >= 0; i--)
            {
                var record = candidates[i];
                TObject? obj = ResolveObjectPlacementAsset<TObject>(
                    record,
                    expectedObjectFamilyClassId);
                if (obj is null)
                    continue;
                client.ScriptGridQueries.Bind(obj.valueId!, GridValueId, layerId, record.InstanceId);
                return obj;
            }
            return null;
        }

        internal virtual IReadOnlyList<NeoObjectProjection> ResolveObjectsAtCell(
            string layerId,
            Vector2Int cell,
            string expectedObjectFamilyClassId = "")
        {
            var objects = new List<NeoObjectProjection>();
            foreach (var record in LookupCache.ObjectCandidatesAt(layerId, cell))
            {
                var resolved = ResolveObjectRecord(layerId, record, expectedObjectFamilyClassId);
                if (resolved is null)
                    continue;
                objects.Add(resolved);
            }
            objects.Sort((left, right) =>
            {
                int order = left.Order.CompareTo(right.Order);
                return order != 0
                    ? order
                    : left.InstanceId.Value.CompareTo(right.InstanceId.Value);
            });
            return objects;
        }

        internal NeoObjectProjection? ResolveObjectAtCellCached(
            string layerId,
            Vector2Int cell,
            string expectedObjectFamilyClassId = "")
        {
            var objects = ResolveObjectsAtCell(layerId, cell, expectedObjectFamilyClassId);
            return objects.Count == 0 ? null : objects[objects.Count - 1];
        }

        internal IReadOnlyList<NeoObjectProjection> ResolveObjectsAtCellCached(
            string layerId,
            Vector2Int cell,
            string expectedObjectFamilyClassId = "")
        {
            return ResolveObjectsAtCell(layerId, cell, expectedObjectFamilyClassId);
        }

        internal virtual IReadOnlyList<NeoObjectProjection> GetObjectProjections(
            string layerId,
            string expectedObjectFamilyClassId = "")
        {
            var objects = new List<NeoObjectProjection>();
            foreach (var record in LookupCache.ObjectRecords(layerId))
            {
                var resolved = ResolveObjectRecord(layerId, record, expectedObjectFamilyClassId);
                if (resolved is null)
                    continue;
                objects.Add(resolved);
            }
            return objects;
        }

        internal IReadOnlyList<NeoGeneratedClassValue> GetObjectValues(
            string layerId, string expectedObjectFamilyClassId = "") =>
            ReadObjects(layerId, expectedObjectFamilyClassId);

        private IReadOnlyList<NeoGeneratedClassValue> ReadObjects(string layerId, string expectedFamily)
        {
            using var read = LookupCache.ReadObjects(layerId);
            return ResolveObjectValues(layerId, read.Items, expectedFamily);
        }

        internal IReadOnlyList<NeoGeneratedClassValue> GetObjectValues(
            string layerId, Vector2Int cell, string expectedObjectFamilyClassId = "") =>
            ResolveObjectValues(layerId, LookupCache.ObjectCandidatesAt(layerId, cell), expectedObjectFamilyClassId);

        private IReadOnlyList<NeoGeneratedClassValue> ResolveObjectValues(
            string layerId, IReadOnlyList<NeoObjectPlacementRecord> records, string expectedFamilyClassId)
        {
            var values = new List<NeoGeneratedClassValue>(records.Count);
            for (int i = 0; i < records.Count; i++)
            {
                var value = ResolveObjectValue(layerId, records[i], expectedFamilyClassId);
                if (value is not null)
                    values.Add(value);
            }
            return values;
        }

        internal NeoGeneratedClassValue? GetObjectValue(
            string layerId, NeoObjectInstanceId instanceId, string expectedObjectFamilyClassId = "") =>
            LookupCache.ObjectRecord(layerId, instanceId.Value) is NeoObjectPlacementRecord record
                ? ResolveObjectValue(layerId, record, expectedObjectFamilyClassId) : null;

        private NeoGeneratedClassValue? ResolveObjectValue(
            string layerId, NeoObjectPlacementRecord record, string expectedFamilyClassId)
        {
            var value = ResolveObjectPlacementAsset<NeoGeneratedClassValue>(record, expectedFamilyClassId);
            if (value is not null)
                client.ScriptGridQueries.Bind(value.valueId!, GridValueId, layerId, record.InstanceId);
            return value;
        }

        internal virtual NeoObjectProjection? ResolveObjectInstance(
            string layerId,
            NeoObjectInstanceId instanceId,
            string expectedObjectFamilyClassId = "")
        {
            return LookupCache.ObjectRecord(layerId, instanceId.Value) is NeoObjectPlacementRecord record
                ? ResolveObjectRecord(layerId, record, expectedObjectFamilyClassId)
                : null;
        }

        private NeoObjectProjection? ResolveObjectRecord(
            string layerId,
            NeoObjectPlacementRecord record,
            string expectedObjectFamilyClassId)
        {
            var obj = ResolveObjectValue(layerId, record, expectedObjectFamilyClassId);
            if (obj is null)
                return null;
            return new NeoObjectProjection(
                record.InstanceId,
                layerId,
                record.Cell,
                record.Footprint,
                obj,
                record.Order);
        }

        private TGenerated? ResolveObjectPlacementAsset<TGenerated>(
            NeoObjectPlacementRecord record,
            string expectedFamilyClassId)
            where TGenerated : class, INeoValueReference
        {
            if (!ClassExtendsClass(record.AssetClassId, expectedFamilyClassId))
                return null;
            // The placement row is the durable runtime object identity. Its
            // graph overlays authored defaults with placement-owned rows;
            // resolving assetValueId here would return one shared wrapper and
            // make writes from two placements alias each other.
            object? resolved = NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                record.InstanceId,
                readOnlyFactories,
                writableFactories,
                record.Ownership);
            if (resolved is not NeoGeneratedClassValue generated
                || !ClassExtendsClass(
                    generated.classId ?? record.AssetClassId,
                    record.AssetClassId))
            {
                return null;
            }
            return resolved as TGenerated;
        }

        // -------------------------------------------------------------------
        // Generated-value resolution and type checks.
        // -------------------------------------------------------------------

        protected TGenerated? ResolveGeneratedValue<TGenerated>(
            string valueId,
            string expectedFamilyClassId)
            where TGenerated : class, INeoValueReference
        {
            if (!ValueExtendsClass(valueId, expectedFamilyClassId))
                return null;
            object? resolved = NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                valueId,
                readOnlyFactories,
                writableFactories);
            return resolved as TGenerated;
        }

        internal NeoGeneratedClassValue? ResolveGeneratedClassValue(string valueId)
        {
            if (string.IsNullOrEmpty(valueId))
                return null;
            object? resolved = NeoGeneratedTypesSupport.ResolveClassValue(
                client,
                valueId,
                readOnlyFactories,
                writableFactories);
            return resolved as NeoGeneratedClassValue;
        }

        protected bool ValueExtendsClass(string valueId, string expectedFamilyClassId)
        {
            if (string.IsNullOrEmpty(expectedFamilyClassId))
                return true;
            if (!client.TryGetValue(valueId, out ObjectMemberValue? row))
                return false;
            string? classId = row.classId;
            if (string.IsNullOrEmpty(classId))
                return false;
            return ClassExtendsClass(classId!, expectedFamilyClassId);
        }

        protected bool ClassExtendsClass(string classId, string expectedClassId)
        {
            if (string.IsNullOrEmpty(expectedClassId) || classId == expectedClassId)
                return true;
            var visited = new HashSet<string>();
            string? cursor = classId;
            while (!string.IsNullOrEmpty(cursor))
            {
                if (!visited.Add(cursor!))
                    return false;
                if (cursor == expectedClassId)
                    return true;
                if (!client.classes.TryGetValue(cursor!, out var schemaClass))
                    return false;
                cursor = schemaClass.extendsClassId;
            }
            return false;
        }

        // -------------------------------------------------------------------
        // Values-native grid model resolution. Grid value → "Children"
        // ordered list → layer link values; each link resolves its target
        // layer (Lookup) and its containment list value ("Tiles"/"Objects").
        // Every id consulted is added to `dependencyIds` so the lookup cache
        // can invalidate on value-change events.
        // -------------------------------------------------------------------

        internal IReadOnlyList<NeoGridLayerLinkModel> ResolveGridLinks(HashSet<string>? dependencyIds)
        {
            var links = new List<NeoGridLayerLinkModel>();
            foreach (var linkValueId in ResolveGridLinkIds(dependencyIds))
            {
                var link = ResolveLinkModel(linkValueId, dependencyIds);
                if (link is not null)
                    links.Add(link);
            }
            return links;
        }

        /// <summary>
        /// The grid's link <paramref name="linkValueId"/> when its children
        /// hold it exactly once, resolving no other link.
        /// </summary>
        internal NeoGridLayerLinkModel? ResolveGridLink(string linkValueId)
        {
            if (client.UnobservedPlacementGraph(GridValueId) is { } graph)
                return graph.Nodes.TryGetValue(linkValueId, out var node) && node.Parent is null ? node.Link : null;
            bool found = false;
            foreach (var id in ResolveGridLinkIds(null))
            {
                if (id != linkValueId)
                    continue;
                if (found)
                    return null;
                found = true;
            }
            return found ? ResolveLinkModel(linkValueId, null) : null;
        }

        private IReadOnlyList<string> ResolveGridLinkIds(HashSet<string>? dependencyIds)
        {
            dependencyIds?.Add(GridValueId);
            if (client.ResolveValueRow(GridValueId) is not ObjectMemberValue gridRow)
                return Array.Empty<string>();
            if (gridRow.IsRemoved)
                return Array.Empty<string>();
            string? gridClassId = NeoGeneratedTypesSupport.ResolveClassValueClassId(client, GridValueId, gridRow);
            if (gridClassId is null)
                return Array.Empty<string>();
            string? childrenKey = FindSchemaKey(gridClassId, ChildrenKeyCandidates);
            if (childrenKey is null)
                return Array.Empty<string>();
            if (client.ResolveClassChildRow(gridRow, childrenKey)
                    is not ArrayMemberValue childrenList)
            {
                return Array.Empty<string>();
            }
            return ResolveListEntryIds(childrenList.id, dependencyIds);
        }

        private NeoGridLayerLinkModel? ResolveLinkModel(
            string linkValueId,
            HashSet<string>? dependencyIds)
        {
            dependencyIds?.Add(linkValueId);
            if (client.ResolveValueRow(linkValueId) is not ObjectMemberValue linkRow)
                return null;
            if (linkRow.IsRemoved)
                return null;
            if (string.IsNullOrEmpty(linkRow.classId))
                return null;
            string classId = linkRow.classId!;
            string? tilesKey = FindSchemaKey(classId, TilesKeyCandidates);
            if (tilesKey is not null
                && client.ResolveClassChildRow(linkRow, tilesKey)
                    is ArrayMemberValue tilesList)
            {
                string tilesListId = tilesList.id;
                string layerId = NeoWorldLayerLinkResolver.ResolveTargetLayerClassId(
                    client,
                    linkValueId,
                    classId,
                    isTileLink: true);
                string? layerOverrideValueId = ResolveLayerOverrideValueId(
                    linkValueId,
                    linkRow,
                    layerId,
                    dependencyIds);
                dependencyIds?.Add(tilesListId);
                return new NeoGridLayerLinkModel(
                    linkValueId,
                    classId,
                    layerId,
                    layerOverrideValueId,
                    tilesListId,
                    isTileLink: true);
            }

            string? objectsKey = FindSchemaKey(classId, ObjectsKeyCandidates);
            if (objectsKey is not null
                && client.ResolveClassChildRow(linkRow, objectsKey)
                    is ArrayMemberValue objectsList)
            {
                string objectsListId = objectsList.id;
                string layerId = NeoWorldLayerLinkResolver.ResolveTargetLayerClassId(
                    client,
                    linkValueId,
                    classId,
                    isTileLink: false);
                string? layerOverrideValueId = ResolveLayerOverrideValueId(
                    linkValueId,
                    linkRow,
                    layerId,
                    dependencyIds);
                dependencyIds?.Add(objectsListId);
                return new NeoGridLayerLinkModel(
                    linkValueId,
                    classId,
                    layerId,
                    layerOverrideValueId,
                    objectsListId,
                    isTileLink: false);
            }
            return null;
        }

        private string? ResolveLayerOverrideValueId(
            string linkValueId,
            ObjectMemberValue linkRow,
            string layerClassId,
            HashSet<string>? dependencyIds)
        {
            string? overrideValueId = ReadDirectReference(linkRow, "layerOverrideValueId");
            if (overrideValueId is null)
                return null;
            dependencyIds?.Add(overrideValueId);
            if (client.ResolveValueRow(overrideValueId) is not ObjectMemberValue overrideRow)
            {
                throw new InvalidOperationException(
                    $"Layer link '{linkValueId}' references missing layer override value '{overrideValueId}'.");
            }
            if (!string.Equals(
                overrideRow.classId,
                layerClassId,
                StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Layer link '{linkValueId}' targets layer class '{layerClassId}', but override value '{overrideValueId}' has class '{overrideRow.classId ?? "<missing>"}'.");
            }
            if (!string.Equals(
                overrideRow.containerId,
                linkValueId,
                StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Layer override value '{overrideValueId}' must be owned by layer link '{linkValueId}', but its container is '{overrideRow.containerId ?? "<missing>"}'.");
            }
            return overrideValueId;
        }

        /// <summary>
        /// Entry value ids of a containment list resolved through the overlay
        /// cascade: inline array entries first (ordered lists and legacy
        /// factory rows), then the unordered membership join (rows carrying
        /// this list value's id as their <see cref="MemberValue.containerId"/>),
        /// id-sorted. A null container value resolves to no entries.
        /// </summary>
        internal IReadOnlyList<string> ResolveListEntryIds(
            string listValueId,
            HashSet<string>? dependencyIds)
        {
            dependencyIds?.Add(listValueId);
            return client.ResolveValueRow(listValueId) is ArrayMemberValue { IsRemoved: false } list
                ? NeoMemberList.ResolveEntryValueIds(client, list, isUnordered: true)
                : Array.Empty<string>();
        }

        internal NeoTileLayerBuild BuildTileLayerRecords(string layerId)
        {
            var build = new NeoTileLayerBuild();
            var graph = PlacementGraph;
            graph.IncludeUnboundStructure(build.DependencyIds);
            foreach (var node in graph.Ordered)
            {
                if (node.Link is not { IsTileLink: true } link || link.LayerId != layerId)
                    continue;
                build.DependencyIds.Add(link.ListValueId);
                node.IncludeTransform(build.DependencyIds, enabled: true);
                if (!node.Enabled)
                    continue;
                if (node.RootObjectId is not null)
                    build.CarriedLinkIds.Add(link.LinkValueId);
                var ownership = ResolveCollectionOwnership(link);
                foreach (string id in ResolveListEntryIds(link.ListValueId, build.DependencyIds))
                {
                    var record = ResolvePlacementRecord(
                        node.RootObjectId is null ? id : $"{node.RootObjectId}:{link.LinkValueId}:{id}",
                        id, node.Cell, build.Records.Count + (build.Ranges?.Items.Count ?? 0), link.LinkValueId, node.RootObjectId,
                        CellKeyCandidates, build.DependencyIds, ownership);
                    if (record is not null && client.ResolveValueRow(id) is ObjectMemberValue { tileSize: not null } rectangle)
                        (build.Ranges ??= new()).Add(new NeoTileRange(record, rectangle, record.Cell - node.Cell));
                    else if (record is not null)
                        build.Records.Add(record);
                    else
                        build.SkippedEntries = true;
                }
            }
            return build;
        }

        internal bool HasObjectCarriedPlacements(ObjectMemberValue row, HashSet<string> dependencies)
        {
            var visiting = client.RentIdSet();
            try
            {
                return HasLinks(row, visiting);
            }
            finally
            {
                client.ReturnIdSet(visiting);
            }
            bool HasLinks(ObjectMemberValue owner, HashSet<string> visited)
            {
                if (!visited.Add(owner.id))
                    throw new NeoPlacementValidationException("placement-containment-cycle", $"Cyclic composition at '{owner.id}'.");
                if (client.ResolveClassChildRow(owner, "Children") is not ArrayMemberValue children)
                    return false;
                foreach (string id in ResolveListEntryIds(children.id, dependencies))
                {
                    dependencies.Add(id);
                    if (client.ResolveValueRow(id) is not ObjectMemberValue { IsRemoved: false } child)
                        continue;
                    if (client.HasWorldKind(child.classId, "tileLayerLink") || client.HasWorldKind(child.classId, "objectLayerLink")
                        || HasLinks(child, visited))
                        return true;
                }
                visited.Remove(owner.id);
                return false;
            }
        }

        /// <summary>
        /// Whether <paramref name="objectRow"/> still places as
        /// <paramref name="record"/>: the same class, asset, origin and
        /// footprint. Adds the rows its placement reads to
        /// <paramref name="dependencyIds"/>.
        /// </summary>
        internal bool PlacesAs(ObjectMemberValue objectRow, NeoObjectPlacementRecord record, HashSet<string> dependencyIds)
        {
            if (objectRow.classId != record.AssetClassId)
                return false;
            string? assetValueId = ReadDirectReference(objectRow, "assetValueId");
            if (assetValueId != record.AssetValueId)
                return false;
            dependencyIds.Add(objectRow.id);
            ReadObjectOrigin(objectRow, dependencyIds);
            if (client.WorldPlacementOrigin(objectRow.id).origin != record.Cell)
                return false;
            IReadOnlyList<Vector2Int> footprint = ReadObjectFootprint(objectRow, record.Cell, dependencyIds);
            if (footprint.Count != record.Footprint.Count)
                return false;
            for (int i = 0; i < footprint.Count; i++)
            {
                if (footprint[i] != record.Footprint[i])
                    return false;
            }
            return true;
        }

        private NeoTilePlacementRecord? ResolvePlacementRecord(
            string instanceId,
            string placementValueId,
            Vector2Int origin,
            int order,
            string sourceTileLayerLinkId,
            string? sourceObjectInstanceId,
            string[] cellKeyCandidates,
            HashSet<string>? dependencyIds,
            NeoValueOwnership? ownership)
        {
            dependencyIds?.Add(placementValueId);
            if (client.ResolveValueRow(placementValueId) is not ObjectMemberValue placementRow)
                return null;
            if (placementRow.IsRemoved)
                return null;
            if (string.IsNullOrEmpty(placementRow.classId))
                return null;

            string? cellKey = FindSchemaKey(placementRow.classId!, cellKeyCandidates);
            if (cellKey is null)
                return null;
            if (client.ResolveClassChildRow(placementRow, cellKey)
                    is not MemberValue cellRow)
            {
                return null;
            }
            string cellValueId = cellRow.id;
            dependencyIds?.Add(cellValueId);
            Vector2Int? cell = ReadCellRow(cellValueId);
            if (cell is null)
                return null;

            return new NeoTilePlacementRecord(
                instanceId,
                placementValueId,
                CheckedPlacementCell(origin, cell.Value),
                placementRow.classId!,
                ownership,
                order,
                sourceTileLayerLinkId,
                sourceObjectInstanceId,
                placementRow.tilePlacedAt ?? placementRow.updatedAt.EpochMilliseconds,
                cellValueId);
        }

        protected static string? ReadDirectReference(ObjectMemberValue row, string key)
        {
            var id = row.StoredFieldId(key);
            return string.IsNullOrWhiteSpace(id) ? null : id;
        }

        private NeoValueOwnership? ResolveCollectionOwnership(NeoGridLayerLinkModel link)
        {
            string listValueId = link.ListValueId;
            if (link.Collection is null && client.TryInferMemberForValueId(listValueId, out Member? member))
                link.Collection = member as ListMember;
            NeoValueOwnership? ownership = link.Collection is null ? null : client.ConcreteDeclaredOwnership(link.Collection);
            if (ownership is null && client.TryGetValueOwnership(listValueId, out var inherited)
                && inherited != NeoValueOwnership.Asset)
                ownership = inherited;
            return ownership;
        }

        internal List<NeoObjectPlacementRecord> BuildObjectLayerRecords(
            string layerId,
            HashSet<string>? dependencyIds)
        {
            var records = new List<NeoObjectPlacementRecord>();
            var graph = PlacementGraph;
            if (dependencyIds != null)
                graph.IncludeUnboundStructure(dependencyIds);
            foreach (var node in graph.Ordered)
            {
                // An empty link still supplies the origin for the first insertion.
                if (dependencyIds != null && node.Link is { IsTileLink: false } link && link.LayerId == layerId)
                    node.IncludeTransform(dependencyIds);
                if (node.PlacementLayerId != layerId)
                    continue;
                if (dependencyIds != null && node.PositionRowId is { } position)
                    dependencyIds.Add(position);
                var row = node.Row;
                string? assetValueId = ReadDirectReference(row, "assetValueId");
                records.Add(new NeoObjectPlacementRecord(row.id, node.Cell,
                    ReadObjectFootprint(row, node.Cell, dependencyIds), records.Count,
                    row.classId!, assetValueId, node.Ownership, node.SourceLinkId, node.ParentObjectId));
            }
            return records;
        }

        internal Vector2Int ReadObjectOrigin(
            ObjectMemberValue objectRow,
            HashSet<string>? dependencyIds)
        {
            string? positionKey = FindSchemaKey(objectRow.classId!, PositionKeyCandidates);
            if (positionKey is null)
                return Vector2Int.zero;
            if (client.ResolveClassChildRow(objectRow, positionKey)
                    is not MemberValue positionRow)
            {
                return Vector2Int.zero;
            }
            string positionRowId = positionRow.id;
            dependencyIds?.Add(positionRowId);
            return ReadCellRow(positionRowId) ?? Vector2Int.zero;
        }

        /// <summary>
        /// The cells an object's placement tiles reserve. An object without
        /// placement tiles reserves none: it neither blocks nor answers cell queries.
        /// </summary>
        internal IReadOnlyList<Vector2Int> ReadObjectFootprint(
            ObjectMemberValue objectRow,
            Vector2Int origin,
            HashSet<string>? dependencyIds)
        {
            string? placementTilesKey = FindSchemaKey(
                objectRow.classId!,
                PlacementTilesKeyCandidates);
            if (placementTilesKey is null
                || client.ResolveClassChildRow(objectRow, placementTilesKey)
                    is not ArrayMemberValue placementTilesList)
            {
                return Array.Empty<Vector2Int>();
            }
            string placementTilesListId = placementTilesList.id;

            IReadOnlyList<string> placementValueIds = ResolveListEntryIds(
                placementTilesListId,
                dependencyIds);
            return ReadObjectFootprint(
                placementValueIds,
                origin,
                dependencyIds);
        }

        protected IReadOnlyList<Vector2Int> ReadProspectiveObjectFootprint(
            string objectClassId,
            string? objectValueId,
            Vector2Int origin)
        {
            IReadOnlyDictionary<string, string>? authoredValues =
                objectValueId is not null
                && client.ResolveValueRow(objectValueId) is ObjectMemberValue assetRow
                    ? assetRow.value
                    : null;
            MergedSchemaEntry? placementTilesEntry = FindSchemaEntry(
                objectClassId,
                PlacementTilesKeyCandidates);
            if (placementTilesEntry is null)
            {
                return Array.Empty<Vector2Int>();
            }

            if (authoredValues is not null
                && authoredValues.TryGetValue(
                    placementTilesEntry.schemaKey,
                    out var placementTilesListId))
            {
                return ReadObjectFootprint(
                    ResolveListEntryIds(placementTilesListId, null),
                    origin,
                    null);
            }

            if (!client.TryGetMember(
                    placementTilesEntry.memberId,
                    out Json.Member? placementTilesMember)
                || placementTilesMember is not ListMember listMember)
            {
                return Array.Empty<Vector2Int>();
            }
            if (listMember.valueId is not null)
            {
                return ReadObjectFootprint(
                    ResolveListEntryIds(listMember.valueId, null),
                    origin,
                    null);
            }
            return ReadObjectFootprint(
                listMember.defaultValue?.value ?? Array.Empty<string>(),
                origin,
                null);
        }

        internal static Vector2Int RoundedPlacementCell(double x, double y)
        {
            x = Math.Round(x, MidpointRounding.ToEven);
            y = Math.Round(y, MidpointRounding.ToEven);
            if (double.IsNaN(x) || double.IsNaN(y) || x < int.MinValue || x > int.MaxValue || y < int.MinValue || y > int.MaxValue)
                throw new NeoPlacementValidationException("tile-cell-invalid", "Placement cell exceeds the supported integer range.");
            return new Vector2Int((int)x, (int)y);
        }

        internal static Vector2Int CheckedPlacementCell(Vector2Int origin, Vector2Int offset)
        {
            long x = (long)origin.x + offset.x;
            long y = (long)origin.y + offset.y;
            if (x < int.MinValue || x > int.MaxValue || y < int.MinValue || y > int.MaxValue)
                throw new NeoPlacementValidationException("tile-cell-invalid", "Placement footprint exceeds the supported integer range.");
            return new Vector2Int((int)x, (int)y);
        }

        private IReadOnlyList<Vector2Int> ReadObjectFootprint(
            IReadOnlyList<string> placementValueIds,
            Vector2Int origin,
            HashSet<string>? dependencyIds)
        {
            if (placementValueIds.Count == 0)
            {
                return Array.Empty<Vector2Int>();
            }

            var cells = new List<Vector2Int>(placementValueIds.Count);
            HashSet<Vector2Int>? seen = null;
            string? lastPlacementClassId = null;
            string? lastCellKey = null;
            foreach (string placementValueId in placementValueIds)
            {
                dependencyIds?.Add(placementValueId);
                if (client.ResolveValueRow(placementValueId)
                    is not ObjectMemberValue placementRow)
                {
                    continue;
                }
                if (placementRow.IsRemoved
                    || string.IsNullOrEmpty(placementRow.classId))
                {
                    continue;
                }

                if (!string.Equals(
                    lastPlacementClassId,
                    placementRow.classId,
                    StringComparison.Ordinal))
                {
                    lastPlacementClassId = placementRow.classId;
                    lastCellKey = FindSchemaKey(
                        placementRow.classId!,
                        CellKeyCandidates);
                }
                if (lastCellKey is null
                    || client.ResolveClassChildRow(placementRow, lastCellKey)
                        is not MemberValue cellRow)
                {
                    continue;
                }
                string cellValueId = cellRow.id;

                dependencyIds?.Add(cellValueId);
                Vector2Int? offset = ReadCellRow(cellValueId);
                if (offset is null)
                    continue;
                Vector2Int cell = CheckedPlacementCell(origin, offset.Value);
                if (cells.Count == 0)
                {
                    cells.Add(cell);
                    continue;
                }
                seen ??= new HashSet<Vector2Int>(cells);
                if (seen.Add(cell))
                    cells.Add(cell);
            }

            if (cells.Count == 0)
                return Array.Empty<Vector2Int>();
            return cells;
        }

        internal IReadOnlyList<string> ResolveTileLayerIds() => PlacementGraph.TileLayerIds;

        internal IReadOnlyList<string> ResolveObjectLayerIds() => PlacementGraph.ObjectLayerIds;

        // -------------------------------------------------------------------
        // Row-shape helpers.
        // -------------------------------------------------------------------

        private Vector2Int? ReadCellRow(string valueId)
        {
            var vector = ReadVectorRow(valueId);
            if (vector is null)
                return null;
            return RoundedPlacementCell(vector.Value.x, vector.Value.y);
        }

        private (double x, double y)? ReadVectorRow(string valueId) => ReadVector(client.ResolveValueRow(valueId));

        private static (double x, double y)? ReadVector(MemberValue? row)
        {
            switch (row)
            {
                case Vector2MemberValue v2 when v2.value is not null:
                    return (v2.value.x, v2.value.y);
                case Vector3MemberValue v3 when v3.value is not null:
                    return (v3.value.x, v3.value.y);
                default:
                    return null;
            }
        }

        /// <summary>Case-insensitive schema-key match over a class's merged
        /// inheritance schema, first candidate wins.</summary>
        protected string? FindSchemaKey(string classId, string[] keyCandidates)
        {
            return FindSchemaEntry(classId, keyCandidates)?.schemaKey;
        }

        /// <summary>The member id backing a schema key on a class's merged
        /// schema (first candidate match), or null.</summary>
        protected string? FindSchemaMemberId(string classId, string[] keyCandidates)
        {
            return FindSchemaEntry(classId, keyCandidates)?.memberId;
        }

        private MergedSchemaEntry? FindSchemaEntry(
            string classId,
            string[] keyCandidates)
        {
            if (!client.classes.ContainsKey(classId))
                return null;
            try
            {
                var schema = client.ResolveClassNode(classId);
                foreach (string key in keyCandidates)
                    if (schema.SurfaceMember(key) is { } entry)
                        return entry;
                return null;
            }
            catch (CircularInheritanceError)
            {
                return null;
            }
        }

        protected static int CombineTileLayerLinkOrder(int sourceOrder, int tileOrder)
        {
            long combined = ((long)sourceOrder * 1000L) + tileOrder;
            if (combined > int.MaxValue)
                return int.MaxValue;
            if (combined < int.MinValue)
                return int.MinValue;
            return (int)combined;
        }
    }

    public sealed class NeoTileGridPrimitive : NeoReadOnlyTileGridPrimitive
    {
        private readonly NeoValueOwnership writeOwnership;

        private NeoTileGridPrimitive(
            NeoClient client,
            string gridValueId,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory>? readOnlyFactories = null,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.WritableClassFactory>? writableFactories = null,
            IReadOnlyDictionary<Type, string>? classIdsByType = null,
            NeoValueOwnership writeOwnership = NeoValueOwnership.Save)
            : base(client, gridValueId, readOnlyFactories, writableFactories, classIdsByType)
        {
            this.writeOwnership = writeOwnership;
        }

        public NeoValueOwnership WriteOwnership => writeOwnership;
        public NeoTileGridLifecycle? Lifecycle
        {
            get => LookupCache.Lifecycle;
            set => LookupCache.Lifecycle = value;
        }

        internal void BeforeLinkPlacement(string linkId, string layerId, Vector2Int cell, NeoGeneratedClassValue entry, bool tile)
        {
            if (Lifecycle is null)
                return;
            if (!tile)
            {
                Lifecycle.BeforeSpawnObject(new NeoObjectSpawnContext(this, layerId, cell,
                    entry.valueId!, entry, entry.valueId, entry.classId!));
                return;
            }
            NeoTilePlacementRecord? existing = null;
            foreach (var candidate in LookupCache.TileCandidatesAt(layerId, cell))
                if (candidate.SourceTileLayerLinkId == linkId)
                    existing = candidate;
            Lifecycle.BeforeSetTile(new NeoTileSetContext(this, layerId, cell, entry.valueId!, entry, entry.classId!,
                existing is null ? null : BuildTileInstanceJson(existing, layerId)));
        }

        public static new NeoTileGridPrimitive Resolve(NeoClient client, string gridValueId)
        {
            return ResolveForSave(client, gridValueId);
        }

        public static new NeoTileGridPrimitive Resolve(
            NeoClient client,
            string gridValueId,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory> readOnlyFactories,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.WritableClassFactory> writableFactories)
        {
            return ResolveForSave(client, gridValueId, readOnlyFactories, writableFactories);
        }

        public new static NeoTileGridPrimitive Resolve(
            NeoClient client,
            string gridValueId,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory> readOnlyFactories,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.WritableClassFactory> writableFactories,
            IReadOnlyDictionary<Type, string> classIdsByType)
        {
            return ResolveForSave(
                client,
                gridValueId,
                readOnlyFactories,
                writableFactories,
                classIdsByType);
        }

        public static NeoTileGridPrimitive ResolveForSave(NeoClient client, string gridValueId)
        {
            return ResolveForSave(client, gridValueId, EmptyReadOnlyFactories, EmptyWritableFactories);
        }

        public static NeoTileGridPrimitive ResolveForSave(
            NeoClient client,
            string gridValueId,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory> readOnlyFactories,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.WritableClassFactory> writableFactories)
        {
            return ResolveForSave(
                client,
                gridValueId,
                readOnlyFactories,
                writableFactories,
                EmptyClassIdsByType);
        }

        public static NeoTileGridPrimitive ResolveForSave(
            NeoClient client,
            string gridValueId,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory> readOnlyFactories,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.WritableClassFactory> writableFactories,
            IReadOnlyDictionary<Type, string> classIdsByType)
        {
            return ResolveWithOwnership(
                client,
                gridValueId,
                readOnlyFactories,
                writableFactories,
                classIdsByType,
                NeoValueOwnership.Save);
        }

        public static NeoTileGridPrimitive ResolveForSession(NeoClient client, string gridValueId)
        {
            return ResolveForSession(client, gridValueId, EmptyReadOnlyFactories, EmptyWritableFactories);
        }

        public static NeoTileGridPrimitive ResolveForSession(
            NeoClient client,
            string gridValueId,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory> readOnlyFactories,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.WritableClassFactory> writableFactories)
        {
            return ResolveForSession(
                client,
                gridValueId,
                readOnlyFactories,
                writableFactories,
                EmptyClassIdsByType);
        }

        public static NeoTileGridPrimitive ResolveForSession(
            NeoClient client,
            string gridValueId,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory> readOnlyFactories,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.WritableClassFactory> writableFactories,
            IReadOnlyDictionary<Type, string> classIdsByType)
        {
            return ResolveWithOwnership(
                client,
                gridValueId,
                readOnlyFactories,
                writableFactories,
                classIdsByType,
                NeoValueOwnership.Session);
        }

        private static NeoTileGridPrimitive ResolveWithOwnership(
            NeoClient client,
            string gridValueId,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.ReadOnlyClassFactory> readOnlyFactories,
            IReadOnlyDictionary<string, NeoGeneratedTypesSupport.WritableClassFactory> writableFactories,
            IReadOnlyDictionary<Type, string> classIdsByType,
            NeoValueOwnership writeOwnership)
        {
            if (client is null)
                throw new ArgumentNullException(nameof(client));
            return new NeoTileGridPrimitive(
                client,
                gridValueId,
                readOnlyFactories,
                writableFactories,
                classIdsByType,
                writeOwnership);
        }

        public TLayer BindWritableTileLayer<TLayer>(
            string layerClassId,
            IReadOnlyCollection<string> importedClassIds)
            where TLayer : class
        {
            string? layerOverrideValueId = ResolveLayerOverrideValueId(
                layerClassId,
                isTileLayer: true);
            object value = CreateWritableLayerValue(
                layerClassId,
                layerOverrideValueId,
                $"__neo_grid_tile_layer_rw:{bindingInstanceId}:{GridValueId}:{layerClassId}");
            if (value is not TLayer typed || value is not NeoGeneratedTileLayerValue layer)
            {
                throw new InvalidOperationException(
                    $"Generated class '{layerClassId}' is not the requested authored tile layer '{NeoDiagnostic.NameOf(typeof(TLayer))}'.");
            }
            layer.BindGridLayer(new NeoTileLayerBinding(
                this,
                layerClassId,
                layerOverrideValueId,
                importedClassIds));
            return typed;
        }

        public TLayer BindWritableObjectLayer<TLayer>(
            string layerClassId,
            IReadOnlyCollection<string> importedClassIds)
            where TLayer : class
        {
            string? layerOverrideValueId = ResolveLayerOverrideValueId(
                layerClassId,
                isTileLayer: false);
            object value = CreateWritableLayerValue(
                layerClassId,
                layerOverrideValueId,
                $"__neo_grid_object_layer_rw:{bindingInstanceId}:{GridValueId}:{layerClassId}");
            if (value is not TLayer typed || value is not NeoGeneratedObjectLayerValue layer)
            {
                throw new InvalidOperationException(
                    $"Generated class '{layerClassId}' is not the requested authored object layer '{NeoDiagnostic.NameOf(typeof(TLayer))}'.");
            }
            layer.BindGridLayer(new NeoObjectLayerBinding(
                this,
                layerClassId,
                layerOverrideValueId,
                importedClassIds));
            return typed;
        }

        private object CreateWritableLayerValue(
            string classId,
            string? overrideValueId,
            string memberId)
        {
            if (!writableFactories.TryGetValue(classId, out var factory))
            {
                throw new InvalidOperationException(
                    $"No generated writable factory exists for layer class '{classId}'. Regenerate the project's C# types.");
            }
            var node = new NeoMemberClassWritable(
                client,
                CreateClassDefaultMember(classId, memberId),
                overrideValueId,
                writeOwnership);
            object value = factory(client, node);
            if (overrideValueId is null && value is NeoGeneratedClassValue generated)
            {
                generated.MarkClassDefaultReference();
            }
            return value;
        }

        // -------------------------------------------------------------------
        // Mutations — plain value writes against the containment model:
        // placements are rows in the requested ownership carrying the layer
        // link's list value id as their containerId; removal is a tombstone
        // (authored members) or a row drop (overlay-created members).
        // -------------------------------------------------------------------

        public NeoPlacementOutcome TrySet(
            string layerClassId,
            Vector2Int cell,
            string assetClassId,
            IReadOnlyCollection<string> allowedClassIds)
        {
            try
            {
                var validation = ValidateClassBackedAsset(
                    assetClassId,
                    "tile",
                    allowedClassIds,
                    out NeoGeneratedClassValue? generated);
                return validation ?? TrySetTileCore(
                    layerClassId,
                    cell,
                    assetClassId,
                    generated!);
            }
            catch (NeoPlacementValidationException error)
            {
                return NeoPlacementOutcome.Error(error.ErrorCode, error.Message);
            }
        }

        private NeoPlacementOutcome TrySetTileCore(
            string layerId,
            Vector2Int cell,
            string assetClassId,
            NeoGeneratedClassValue generatedTile)
        {
            NeoTilePlacementRecord? existing;
            if (LookupCache.TileRanges(layerId) is { } index)
            {
                if (index.WinnerAt(cell, out existing, out _) is { } winner)
                    existing = client.TileView(winner, cell);
            }
            else
            {
                var candidates = LookupCache.TileCandidatesAt(layerId, cell);
                existing = candidates.Count == 0 ? null : candidates[candidates.Count - 1];
            }

            if (existing is not null)
            {
                Lifecycle?.BeforeSetTile(new NeoTileSetContext(
                    this,
                    layerId,
                    cell,
                    existing.InstanceId,
                    generatedTile,
                    assetClassId,
                    BuildTileInstanceJson(existing, layerId)));
                var writeError = WritePlacementTileClass(
                    existing,
                    assetClassId);
                if (writeError is not null)
                    return writeError;
                return NeoPlacementOutcome.Success();
            }

            NeoGridLayerLinkModel? targetLink = ResolveDirectWriteTargetLink(
                layerId,
                isTileLayer: true,
                writeOwnership,
                out bool ambiguousTarget);
            if (targetLink is null)
            {
                if (ambiguousTarget)
                {
                    return NeoPlacementOutcome.Error(
                        "tile-grid-layer-link-ambiguous",
                        $"Grid '{GridValueId}' has multiple override-owning tile links targeting layer '{layerId}'; cannot choose where to create a direct tile placement.");
                }
                return NeoPlacementOutcome.Error(
                    "tile-grid-layer-link-missing",
                    $"Grid '{GridValueId}' has no tile layer link targeting layer '{layerId}'; cannot place a tile.");
            }

            var local = LocalPlacementCell(targetLink, cell);
            var instanceId = NeoTileRange.CellId(targetLink.LinkValueId, local);
            Lifecycle?.BeforeSetTile(new NeoTileSetContext(
                this,
                layerId,
                cell,
                instanceId,
                generatedTile,
                assetClassId,
                null));

            if (LookupCache.TileRanges(layerId)?.At(cell) is { } ranges)
                foreach (var range in ranges)
                    if (range.Anchor.SourceTileLayerLinkId == targetLink.LinkValueId && range.Local + cell - range.Anchor.Cell == local &&
                       (uint)(cell.x - range.Anchor.Cell.x) < (uint)range.Width && (uint)(cell.y - range.Anchor.Cell.y) < (uint)range.Height)
                    {
                        var plan = new NeoWritePlan(client);
                        client.StageTileCell(plan, writeOwnership, range, cell, assetClassId, placed: true);
                        plan.Commit();
                        return NeoPlacementOutcome.Success();
                    }
            var createError = CreatePlacementRows(
                targetLink,
                Guid.NewGuid().ToString(),
                cell,
                assetClassId);
            if (createError is not null)
                return createError;
            return NeoPlacementOutcome.Success();
        }

        public NeoPlacementOutcome TryConvertClass(
            NeoTileInstanceId instanceId,
            string assetClassId,
            IReadOnlyCollection<string> allowedClassIds)
        {
            try
            {
                var validation = ValidateClassBackedAsset(
                    assetClassId,
                    "tile",
                    allowedClassIds,
                    out NeoGeneratedClassValue? generated);
                return validation ?? TryConvertTileCore(
                    instanceId,
                    assetClassId,
                    generated!);
            }
            catch (NeoPlacementValidationException error)
            {
                return NeoPlacementOutcome.Error(error.ErrorCode, error.Message);
            }
        }

        private NeoPlacementOutcome TryConvertTileCore(
            NeoTileInstanceId instanceId,
            string assetClassId,
            NeoGeneratedClassValue generatedTarget)
        {
            if (!TryFindTileRecord(instanceId.Value, out var record, out string layerId))
            {
                return NeoPlacementOutcome.Error(
                    "tile-grid-instance-missing",
                    $"Tile instance '{instanceId.Value}' was not found in grid '{GridValueId}'.");
            }

            BeforeTileConversion(record, layerId, generatedTarget, assetClassId);
            var writeError = WritePlacementTileClass(
                record,
                assetClassId);
            if (writeError is not null)
                return writeError;
            return NeoPlacementOutcome.Success();
        }

        internal void BeforeTileConversion(NeoTilePlacementRecord record, string layerId,
            NeoGeneratedClassValue generatedTarget, string assetClassId)
        {
            Lifecycle?.BeforeConvertTile(new NeoTileConvertContext(
                this,
                layerId,
                record.Cell,
                record.InstanceId,
                generatedTarget,
                assetClassId,
                BuildTileInstanceJson(record, layerId)));
        }

        public NeoPlacementOutcome TryReset(NeoTileInstanceId instanceId)
        {
            try
            {
                if (!TryFindTileRecord(instanceId.Value, out var record, out string layerId))
                {
                    return NeoPlacementOutcome.Error(
                        "tile-grid-instance-missing",
                        $"Tile instance '{instanceId.Value}' was not found in grid '{GridValueId}'.");
                }
                Lifecycle?.BeforeResetTile(new NeoTileResetContext(
                    this,
                    layerId,
                    record.Cell,
                    instanceId.Value,
                    BuildTileInstanceJson(record, layerId)));

                // Restore authored: drop the write-ownership overlay rows (and any
                // tombstones) for the placement subtree so the authored rows —
                // when they exist — resurface. A runtime-created placement has no
                // authored rows to fall back to, so a reset removes it entirely.
                var plan = new NeoWritePlan(client);
                if (client.StageTileCell(plan, writeOwnership, record.PlacementValueId, null))
                {
                    plan.Commit();
                    return NeoPlacementOutcome.Success();
                }
                if (client.HasWritableValue(writeOwnership, record.PlacementValueId))
                    plan.Remove(writeOwnership, record.PlacementValueId);
                if (record.CellValueId is not null && client.HasWritableValue(writeOwnership, record.CellValueId))
                    plan.Remove(writeOwnership, record.CellValueId);
                plan.Commit();
                return NeoPlacementOutcome.Success();
            }
            catch (NeoPlacementValidationException error)
            {
                return NeoPlacementOutcome.Error(error.ErrorCode, error.Message);
            }
        }

        public NeoPlacementOutcome TryRemove(NeoTileInstanceId instanceId)
        {
            try
            {
                if (!TryFindTileRecord(instanceId.Value, out var record, out string layerId))
                {
                    return NeoPlacementOutcome.Error(
                        "tile-grid-instance-missing",
                        $"Tile instance '{instanceId.Value}' was not found in grid '{GridValueId}'.");
                }
                Lifecycle?.BeforeRemoveTile(new NeoTileRemoveContext(
                    this,
                    layerId,
                    record.Cell,
                    instanceId.Value,
                    BuildTileInstanceJson(record, layerId)));

                var plan = new NeoWritePlan(client);
                if (client.StageTileCell(plan, writeOwnership, record.PlacementValueId, string.Empty))
                    plan.Commit();
                else
                    RemoveMemberRow(record.PlacementValueId);
                return NeoPlacementOutcome.Success();
            }
            catch (NeoPlacementValidationException error)
            {
                return NeoPlacementOutcome.Error(error.ErrorCode, error.Message);
            }
        }

        public NeoPlacementOutcome TrySpawn(
            string layerId,
            Vector2Int cell,
            NeoGeneratedClassValue obj,
            IReadOnlyCollection<string>? allowedClassIds = null)
        {
            try
            {
                if (obj is null)
                    throw new ArgumentNullException(nameof(obj));
                if (!ReferenceEquals(obj.Client, client))
                    throw new ArgumentException("Cannot spawn an object constructed by another client.", nameof(obj));
                if (!TryValidateGeneratedValue(
                        obj, string.Empty, "object",
                        out string? valueId, out string? classId,
                        out NeoGeneratedClassValue? generated,
                        allowedClassIds, out NeoPlacementOutcome? error))
                    return error!;
                if (!client.HasWorldKind(classId, "object"))
                    throw new ArgumentException($"Class '{classId}' is not a placeable object.", nameof(obj));
                var placement = client.CheckPlacementOwnership(writeOwnership, obj);
                return TrySpawnObjectReference(layerId, cell, classId!, valueId, generated!, placement);
            }
            catch (NeoPlacementValidationException error)
            {
                return NeoPlacementOutcome.Error(error.ErrorCode, error.Message);
            }
        }

        internal NeoPlacementOutcome? ObjectPlacementConflict(
            string layerId, Vector2Int cell, string objectClassId, string? objectValueId)
        {
            IReadOnlyList<Vector2Int> footprint = ReadProspectiveObjectFootprint(
                objectClassId,
                objectValueId,
                cell);
            if (LookupCache.TryGetObjectCandidateAtAny(
                layerId,
                footprint,
                out NeoObjectPlacementRecord? occupant,
                out Vector2Int occupiedCell))
            {
                return NeoPlacementOutcome.Error(
                    "tile-grid-object-cell-occupied",
                    $"Object layer '{layerId}' already has object instance '{occupant!.Value.InstanceId}' at cell ({occupiedCell.x}, {occupiedCell.y}).");
            }

            return null;
        }

        private NeoPlacementOutcome TrySpawnObjectReference(
            string layerId,
            Vector2Int cell,
            string objectClassId,
            string? objectValueId,
            NeoGeneratedClassValue generatedObject,
            (NeoValueOwnership store, long? transferRevision) placement)
        {
            NeoPlacementOutcome? conflict = ObjectPlacementConflict(layerId, cell, objectClassId, objectValueId);
            if (conflict is not null)
                return conflict;

            NeoGridLayerLinkModel? targetLink = ResolveDirectWriteTargetLink(
                layerId,
                isTileLayer: false,
                writeOwnership,
                out bool ambiguousTarget);
            if (targetLink is null)
            {
                if (ambiguousTarget)
                {
                    return NeoPlacementOutcome.Error(
                        "tile-grid-layer-link-ambiguous",
                        $"Grid '{GridValueId}' has multiple override-owning object links targeting layer '{layerId}'; cannot choose where to create a direct object placement.");
                }
                return NeoPlacementOutcome.Error(
                    "tile-grid-layer-link-missing",
                    $"Grid '{GridValueId}' has no object layer link targeting layer '{layerId}'; cannot spawn an object.");
            }
            if (!client.TryInferMemberForValueId(targetLink.ListValueId, out Json.Member? listMember)
                || listMember is not ListMember objectsMember)
                throw new InvalidOperationException($"Object list '{targetLink.ListValueId}' has no List member declaration.");
            string instanceId = objectValueId!;

            var plan = new NeoWritePlan(client) { PlacementGridId = GridValueId };
            var objects = (NeoMemberListWritable)NeoMember.CreateWritable(
                client, objectsMember, targetLink.ListValueId, writeOwnership);
            var offset = client.WorldPlacementOffset(targetLink.LinkValueId).offset;
            client.PrepareConstructedPlacement(plan, objects, generatedObject, (cell.x - offset.x, cell.y - offset.y), tile: false, placement);
            plan.ObjectInsertion = (GridValueId, layerId, targetLink.ListValueId, instanceId);
            if (Lifecycle is not null)
                client.ValidatePlacementCandidate(plan);
            Lifecycle?.BeforeSpawnObject(new NeoObjectSpawnContext(
                this,
                layerId,
                cell,
                instanceId,
                generatedObject,
                objectValueId,
                objectClassId));

            plan.Commit();
            return NeoPlacementOutcome.Success();
        }

        public NeoPlacementOutcome TryDespawnObject(NeoObjectInstanceId instanceId)
        {
            try
            {
                if (!TryFindObjectRecord(instanceId.Value, out var record, out string layerId))
                {
                    return NeoPlacementOutcome.Error(
                        "tile-grid-instance-missing",
                        $"Object instance '{instanceId.Value}' was not found in grid '{GridValueId}'.");
                }
                Lifecycle?.BeforeDespawnObject(new NeoObjectDespawnContext(
                    this,
                    layerId,
                    record.Value.Cell,
                    instanceId.Value,
                    BuildObjectInstanceJson(record.Value, layerId)));

                RemoveMemberRow(record.Value.InstanceId);
                return NeoPlacementOutcome.Success();
            }
            catch (NeoPlacementValidationException error)
            {
                return NeoPlacementOutcome.Error(error.ErrorCode, error.Message);
            }
        }

        // -------------------------------------------------------------------
        // Mutation plumbing.
        // -------------------------------------------------------------------

        private bool TryFindTileRecord(
            string instanceId,
            [NotNullWhen(true)] out NeoTilePlacementRecord? record,
            out string layerId)
        {
            foreach (var candidateLayerId in LookupCache.TileLayerIds)
            {
                if (LookupCache.ExactTileInstanceRecord(candidateLayerId, instanceId) is not { } candidate)
                    continue;
                record = candidate;
                layerId = candidateLayerId;
                return true;
            }
            record = null;
            layerId = "";
            return false;
        }

        private bool TryFindObjectRecord(
            string instanceId,
            [NotNullWhen(true)] out NeoObjectPlacementRecord? record,
            out string layerId)
        {
            foreach (var candidateLayerId in ResolveObjectLayerIds())
            {
                var candidate = Lifecycle is null
                    ? LookupCache.ObjectPlacement(candidateLayerId, instanceId)
                    : LookupCache.ObjectRecord(candidateLayerId, instanceId);
                if (candidate is null)
                    continue;
                record = candidate;
                layerId = candidateLayerId;
                return true;
            }
            record = null;
            layerId = "";
            return false;
        }

        private Vector2Int LocalPlacementCell(NeoGridLayerLinkModel link, Vector2Int cell)
        {
            var origin = client.WorldPlacementOrigin(link.LinkValueId).origin;
            long x = (long)cell.x - origin.x;
            long y = (long)cell.y - origin.y;
            if (x < int.MinValue || x > int.MaxValue || y < int.MinValue || y > int.MaxValue)
                throw new NeoPlacementValidationException("tile-cell-invalid", "Placement cell exceeds the supported integer range.");
            return new Vector2Int((int)x, (int)y);
        }

        private NeoPlacementOutcome? CreatePlacementRows(
            NeoGridLayerLinkModel link,
            string placementValueId,
            Vector2Int cell,
            string assetClassId)
        {
            string? tilesMemberId = FindSchemaMemberId(link.LinkClassId, TilesKeyCandidatesForWrite);
            if (tilesMemberId is null)
            {
                return NeoPlacementOutcome.Error(
                    "tile-grid-link-tiles-member-missing",
                    $"Tile layer link class '{link.LinkClassId}' has no 'Tiles' schema member; cannot create a placement.");
            }
            if (!client.members.TryGetValue(tilesMemberId, out var tilesMember)
                || tilesMember is not ListMember tilesList)
            {
                return NeoPlacementOutcome.Error(
                    "tile-grid-link-tiles-member-invalid",
                    $"Member '{tilesMemberId}' backing the link's Tiles list is not a List member.");
            }
            if (!client.members.TryGetValue(tilesList.entryMemberId, out var entryMember)
                || entryMember is not ClassMember entryClassMember
                || string.IsNullOrEmpty(entryClassMember.DeclaredClassId))
            {
                return NeoPlacementOutcome.Error(
                    "tile-grid-placement-entry-member-invalid",
                    $"Entry member '{tilesList.entryMemberId}' of the link's Tiles list does not declare a placement class.");
            }
            string placementClassId = assetClassId;
            string? cellKey = FindSchemaKey(placementClassId, CellKeyCandidatesForWrite);
            if (cellKey is null)
            {
                return NeoPlacementOutcome.Error(
                    "tile-grid-placement-cell-key-missing",
                    $"Placement class '{placementClassId}' has no 'Cell' schema key.");
            }
            cell = LocalPlacementCell(link, cell);
            NeoTimestamp now = NeoTimestamp.Now();
            // Storage partitions: the placement subtree lives in its
            // container's partition. The placement row would inherit through
            // its containerId; its owned Cell child has no
            // containment edge of their own, so the whole subtree is stamped
            // here at creation.
            string? partitionMapKey = client.ResolveValueRow(link.ListValueId)?.mapKey;
            var cellRow = new Vector2MemberValue
            {
                id = Guid.NewGuid().ToString(),
                createdAt = now,
                updatedAt = now,
                mapKey = partitionMapKey,
                value = new NeoVector2Value { x = cell.x, y = cell.y },
            };
            var placementValue = new Dictionary<string, string>
            {
                [cellKey] = cellRow.id,
            };
            var placementRow = new ObjectMemberValue
            {
                id = placementValueId,
                tileSize = new[] { 1, 1 },
                createdAt = now,
                updatedAt = now,
                classId = placementClassId,
                containerId = link.ListValueId,
                mapKey = partitionMapKey,
                value = placementValue,
            };
            client.SetWritableValues(writeOwnership, new MemberValue[] { cellRow, placementRow });
            return null;
        }

        private NeoPlacementOutcome? WritePlacementTileClass(
            NeoTilePlacementRecord record,
            string assetClassId)
        {
            if (client.TryTileAddress(record.PlacementValueId, out var address))
            {
                if (client.WritableTileSource(writeOwnership, address.range) == null)
                    return NeoPlacementOutcome.Error("tile-grid-placement-row-missing", "Cannot persist a Session-only tile.");
                client.ConvertTile(writeOwnership, record.PlacementValueId, assetClassId);
                return null;
            }
            if (!client.TryGetWritableShadowSource(
                    writeOwnership,
                    record.PlacementValueId,
                    out ObjectMemberValue? existing))
            {
                return NeoPlacementOutcome.Error(
                    "tile-grid-placement-row-missing",
                    $"Tile placement row '{record.PlacementValueId}' could not be resolved.");
            }
            client.ConvertTile(writeOwnership, existing.id, assetClassId);
            return null;
        }

        /// <summary>
        /// Removes a containment member row per the overlay rules: an
        /// authored member (or a member living in a lower overlay than the
        /// write ownership) gets a removal tombstone in the write ownership;
        /// a member created in the write ownership itself is dropped along
        /// with its owned descendants.
        /// </summary>
        private void RemoveMemberRow(string memberValueId)
        {
            if (client.values.ContainsKey(memberValueId))
            {
                client.WriteRemovalTombstone(writeOwnership, memberValueId);
                return;
            }
            if (client.TryGetWritableValue(writeOwnership, memberValueId, out MemberValue? _))
            {
                var plan = new NeoWritePlan(client);
                var member = client.TryInferMemberForValueId(memberValueId, out var inferred) ? inferred : null;
                client.StageOwnedRemoval(plan, writeOwnership, memberValueId, member);
                plan.Commit();
                return;
            }
            // The row lives in a lower overlay (e.g. session removal of a
            // save-created member): shadow it with a tombstone.
            client.WriteRemovalTombstone(writeOwnership, memberValueId);
        }

        private JObject BuildTileInstanceJson(
            NeoTilePlacementRecord record,
            string layerClassId)
        {
            return new JObject
            {
                ["id"] = record.InstanceId,
                ["classId"] = record.AssetClassId,
                ["position"] = new JObject { ["x"] = record.Cell.x, ["y"] = record.Cell.y },
                ["layerClassId"] = layerClassId,
                ["order"] = record.Order,
            };
        }

        private JObject BuildObjectInstanceJson(NeoObjectPlacementRecord record, string layerId)
        {
            var footprint = new JArray();
            foreach (var cell in record.Footprint)
            {
                footprint.Add(new JObject { ["x"] = cell.x, ["y"] = cell.y });
            }
            return new JObject
            {
                ["id"] = record.InstanceId,
                ["assetValueId"] = record.AssetValueId is null
                    ? JValue.CreateNull()
                    : new JValue(record.AssetValueId),
                ["assetClassId"] = record.AssetClassId,
                ["position"] = new JObject { ["x"] = record.Cell.x, ["y"] = record.Cell.y },
                ["footprint"] = footprint,
                ["layerClassId"] = layerId,
                ["order"] = record.Order,
            };
        }

        private bool TryValidateGeneratedValue(
            INeoValueReference value,
            string expectedFamilyClassId,
            string label,
            out string? valueId,
            out string? classId,
            out NeoGeneratedClassValue? generatedValue,
            IReadOnlyCollection<string>? allowedClassIds,
            out NeoPlacementOutcome? error)
        {
            valueId = value?.valueId;
            classId = null;
            generatedValue = value as NeoGeneratedClassValue;
            error = null;
            if (generatedValue is null)
            {
                error = NeoPlacementOutcome.Error(
                    "tile-grid-value-not-generated",
                    $"Cannot place {label}; value is not a generated Neo class value.");
                return false;
            }
            if (string.IsNullOrEmpty(valueId))
            {
                error = NeoPlacementOutcome.Error(
                    "tile-grid-value-missing-id",
                    $"Cannot place {label}; generated value has no backing value id.");
                return false;
            }
            if (!client.TryGetValue(valueId!, out ObjectMemberValue? row))
            {
                error = NeoPlacementOutcome.Error(
                    "tile-grid-value-missing",
                    $"Cannot place {label}; value '{valueId}' is not present in the project or save graph.");
                return false;
            }
            classId = row.classId;
            if (!ValueExtendsClass(valueId!, expectedFamilyClassId))
            {
                error = NeoPlacementOutcome.Error(
                    "tile-grid-value-wrong-class",
                    $"Cannot place {label} value '{valueId}' in this layer; it does not extend expected class '{expectedFamilyClassId}'.");
                return false;
            }
            if (allowedClassIds is not null && !ContainsClass(allowedClassIds, classId!))
            {
                error = NeoPlacementOutcome.Error(
                    "tile-grid-asset-not-imported",
                    $"Cannot place {label} class '{classId}' in this grid; the class is not in the relation-derived import allow-list.");
                return false;
            }
            return true;
        }

        private NeoPlacementOutcome? ValidateClassBackedAsset(
            string classId,
            string label,
            IReadOnlyCollection<string> allowedClassIds,
            out NeoGeneratedClassValue? generated)
        {
            generated = null;
            if (string.IsNullOrWhiteSpace(classId) || !client.classes.ContainsKey(classId))
            {
                return NeoPlacementOutcome.Error(
                    "tile-grid-asset-class-missing",
                    $"Cannot place {label}; class '{classId}' is missing from the project export.");
            }
            if (!ContainsClass(allowedClassIds, classId))
            {
                return NeoPlacementOutcome.Error(
                    "tile-grid-asset-not-imported",
                    $"Cannot place {label} class '{classId}' in this grid; the class is not in the relation-derived import allow-list.");
            }
            try
            {
                generated = ResolveGeneratedClassDefault(classId);
            }
            catch (InvalidOperationException exception)
            {
                return NeoPlacementOutcome.Error(
                    "tile-grid-asset-class-not-generated",
                    exception.Message);
            }
            return generated is null
                ? NeoPlacementOutcome.Error(
                    "tile-grid-asset-class-not-generated",
                    $"Cannot resolve generated defaults for {label} class '{classId}'.")
                : null;
        }

        private static bool ContainsClass(
            IReadOnlyCollection<string> allowedClassIds,
            string classId)
        {
            foreach (string allowed in allowedClassIds)
            {
                if (string.Equals(allowed, classId, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        // Write paths need the same candidate lists the (protected) read
        // model uses; re-declared privately because the base's arrays are
        // private to it.
        private static readonly string[] TilesKeyCandidatesForWrite = { "Tiles" };
        private static readonly string[] CellKeyCandidatesForWrite = { "Cell", "Position" };
        private static readonly string[] PositionKeyCandidatesForWrite = { "Position" };
        private static readonly string[] SizeKeyCandidatesForWrite = { "Size" };
    }
}
