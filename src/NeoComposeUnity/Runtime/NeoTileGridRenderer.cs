// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using NeoCompose.Runtime.Json;
using UnityEngine;
using UnityEngine.Tilemaps;

namespace NeoCompose.Runtime
{
    public sealed class NeoTileGridRenderOptions
    {
        /// <summary>Maximum tile writes per frame across all layers and sorting orders.</summary>
        public int MaxTilesPerFrame { get; set; } = int.MaxValue;

        public int MaxObjectsPerFrame { get; set; } = int.MaxValue;

        /// <summary>
        /// Cooperative CPU budget shared by all layers. A tile snapshot or one
        /// object spawn can exceed it; the renderer yields before starting more
        /// work. Positive infinity disables the time limit. Explicit tile and
        /// object count limits still apply. Keep the options passed to RenderAsync
        /// and change this property on the main thread to adjust an in-progress
        /// render. The renderer reads it again when it resumes each frame.
        /// </summary>
        public double MaxMillisecondsPerFrame { get; set; } = 8;

        internal double NormalizedMaxMillisecondsPerFrame =>
            MaxMillisecondsPerFrame > 0 ? MaxMillisecondsPerFrame : 8;

        public bool YieldBeforeRender { get; set; } = true;

        public bool LiveSync { get; set; } = true;

        public CancellationToken CancellationToken { get; set; } = default;

        internal int NormalizedMaxTilesPerFrame => Math.Max(1, MaxTilesPerFrame);

        internal int NormalizedMaxObjectsPerFrame => Math.Max(1, MaxObjectsPerFrame);
    }

    /// <summary>
    /// Default runtime renderer for Neo TileGrid content. It renders winning
    /// tile candidates into Unity Tilemaps and object instances into child
    /// GameObjects with SpriteRenderers. Tile layer links, including the ones
    /// an object carries, flatten into their target layer's Tilemap and never
    /// get a GameObject of their own. Advanced SmartTile rules and authored
    /// collider-shape mapping are layered on top of this primitive renderer.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed partial class NeoTileGridRenderer : MonoBehaviour
    {
        [SerializeField]
        private Grid? unityGrid;

        [SerializeField]
        private NeoAssetDatabase? assetDatabase;

        [SerializeField]
        private float cellSize = 1f;

        [SerializeField]
        private bool clearBeforeRender = true;

        [SerializeField]
        private bool renderObjects = true;

        [SerializeField]
        private bool addSpriteBoundsColliders;

        private const int FallbackSortingOrderStride = 1000;

        /// <summary>
        /// Schema key of <see cref="INeoWorldObjectValue.Enabled"/> on the
        /// generated world object base. Used to tell a visibility write apart
        /// from every other member write on a placement.
        /// </summary>
        private const string EnabledMemberKey = "Enabled";
        // The NeoSpriteObject members a SpriteRenderer mirrors. Named here so
        // ChangeCanCarrySpriteState reads as a list of keys rather than as four
        // string literals in a boolean.
        private const string SpriteMemberKey = "Sprite";
        private const string FlipXMemberKey = "FlipX";
        private const string FlipYMemberKey = "FlipY";
        private const string MaskInteractionMemberKey = "MaskInteraction";
        private const string ColliderMemberKey = "Collider";

        private readonly Dictionary<string, TileBase> tileBasesByClassId = new();
        private readonly Dictionary<TileBase, TileClass> tileClasses = new(ReferenceComparer<TileBase>.Instance);
        private readonly Dictionary<(TileBase, int), NeoRuleTile> orderedTiles = new();
        private readonly HashSet<TileBase> transientTileBases =
            new(ReferenceComparer<TileBase>.Instance);
        // The client this renderer draws, attached to it for TryGetGameObject.
        private NeoClient? tileCacheClient;
        private readonly Dictionary<string, TileLayerTargetRegistration>
            tileTargetsByLayerId = new();
        private readonly Dictionary<GameObject, TileLayerTargetRegistration>
            tileTargetsByRoot = new(ReferenceComparer<GameObject>.Instance);
        private readonly Dictionary<Tilemap, TileLayerTargetRegistration>
            tileTargetsByTilemap = new(ReferenceComparer<Tilemap>.Instance);
        private readonly Dictionary<string, Dictionary<Vector2Int, TileBase>> renderedTilesByLayerId = new();
        private Sprite[] usedSprites = Array.Empty<Sprite>();
        private readonly Dictionary<string, IReadOnlyNeoObjectLayerRuntime> objectLayersByLayerId = new();
        private readonly Dictionary<string, GameObject> objectLayerRootsByLayerId = new();
        private readonly Dictionary<NeoObjectInstanceId, GameObject> objectRootsByInstanceId = new();
        private readonly Dictionary<NeoObjectInstanceId, PlacedObjectPosition>
            placedPositionsByInstanceId = new();
        // LateUpdate's write-backs, collected before any is written.
        private readonly List<PlacedObjectPosition> movedPlacements = new();
        // Every GameObject an instance's object graph rendered, paired with the
        // value it came from, so a runtime Enabled write can toggle it without
        // re-walking the composition.
        private readonly Dictionary<NeoObjectInstanceId, ObjectVisibilityIndex>
            objectVisibilityByInstanceId = new();
        // The same GameObjects by value id, for NeoGeneratedWorldObjectValue.TryGetGameObject.
        private readonly Dictionary<string, GameObject> gameObjectsByValueId = new();
        // Placement roots remain independently indexed, but share their authored
        // ancestor's Unity sorting group, even across object layers.
        private readonly Dictionary<string, Transform> sortingGroupContentsByValueId = new();
        private readonly Dictionary<string, HashSet<PlacedObjectPosition>> sortingGroupDescendantsByValueId = new();
        // Every SpriteRenderer an instance rendered from a sprite OBJECT,
        // paired with the value that governs it. See SyncObjectSprites.
        private readonly Dictionary<NeoObjectInstanceId, List<RenderedObjectSprite>>
            objectSpritesByInstanceId = new();
        // Every BoxCollider2D host an instance rendered, paired with the value
        // whose Collider it mirrors. See SyncObjectColliders.
        private readonly Dictionary<NeoObjectInstanceId, List<RenderedObjectCollider>>
            objectCollidersByInstanceId = new();
        private readonly Dictionary<NeoObjectInstanceId, RenderedObjectShape>
            objectShapesByInstanceId = new();
        private readonly Dictionary<string, int> objectLayerFallbackSortingOrdersByLayerId = new();
        private RendererSmartTileNeighborMatcher? smartTileMatcher;
        private NeoTileGridRenderSession? liveSession;
        private readonly Queue<NeoTileGridChangedArgs> pendingGridChanges = new();
        private bool applyingGridChanges;
        private INeoTileGridContent? currentContent;
        private NeoReadOnlyTileGridPrimitive? renderedPrimitive;
        private CancellationTokenSource? activeRenderCancellation;
        private List<TileLayerTargetRegistration>? activeRenderTargets;

        /// <summary>
        /// One world object value and the rendered GameObject its
        /// <see cref="INeoWorldObjectValue.Enabled"/> decides the active state
        /// of. Deactivating a composition root hides its whole subtree, so a
        /// nested part contributes only its own root here.
        /// </summary>
        private sealed class RenderedObjectVisibility
        {
            public RenderedObjectVisibility(INeoWorldObjectValue value, GameObject gameObject)
            {
                Value = value;
                GameObject = gameObject;
            }

            public INeoWorldObjectValue Value
            {
                get;
            }

            public GameObject GameObject
            {
                get;
            }

            /// <summary>
            /// The state last pushed to Unity, or null before the first apply.
            /// Reconciling compares the value against this rather than against
            /// every GameObject's <c>activeSelf</c>, so an unchanged value
            /// costs one managed bool read instead of a native round-trip per
            /// GameObject.
            /// </summary>
            public bool? Applied
            {
                get; set;
            }
            public NestedObjectPositionBinding? PositionBinding
            {
                get; set;
            }
            /// <summary>What NeoScript has seen of the GameObject, when its class has a Unity hook.</summary>
            public NeoLifecycleEntry? Lifecycle
            {
                get; set;
            }
        }

        /// <summary>
        /// Every GameObject one placed instance rendered, paired with the value
        /// that governs its visibility.
        /// </summary>
        private sealed class ObjectVisibilityIndex : IDisposable
        {
            private readonly NeoTileGridRenderer renderer;
            private readonly Action<NeoGeneratedClassValue, NeoMember> instanceChanged;

            public ObjectVisibilityIndex(
                NeoTileGridRenderer renderer,
                Action<NeoGeneratedClassValue, NeoMember> instanceChanged)
            {
                this.renderer = renderer;
                this.instanceChanged = instanceChanged;
            }

            public List<RenderedObjectVisibility> Buckets { get; } = new();

            /// <summary>The instance's object behaviours, parents first; the placed root's is first.</summary>
            public List<NeoObjectBehaviour> Behaviours { get; } = new();

            public void Dispose()
            {
                foreach (var bucket in Buckets)
                {
                    bucket.PositionBinding?.Dispose();
                    if (bucket.Value.valueId is string groupedValueId)
                        renderer.UnregisterSortingGroup(groupedValueId, bucket.GameObject);
                    if (bucket.Value.valueId is string valueId
                        && renderer.gameObjectsByValueId.TryGetValue(valueId, out var registered)
                        && ReferenceEquals(registered, bucket.GameObject))
                        renderer.gameObjectsByValueId.Remove(valueId);
                }
            }

            /// <summary>
            /// Records a rendered GameObject against the value that governs it.
            /// Registration deliberately does not apply that value: the spawn
            /// hook's contract is a fully-built, fully-active subtree, so
            /// <c>SpawnObject</c> applies the whole index in one pass once
            /// <c>NeoObjectBehaviour.Initialize</c> has run.
            /// </summary>
            public void Register(
                INeoWorldObjectValue value,
                GameObject gameObject,
                bool trackPosition = true,
                SortPointPair? sortPoint = null)
            {
                var bucket = new RenderedObjectVisibility(value, gameObject);
                Buckets.Add(bucket);
                if (trackPosition && value is NeoGeneratedClassValue generated)
                {
                    bucket.PositionBinding = new NestedObjectPositionBinding(
                        renderer, value, generated, sortPoint, instanceChanged);
                    bucket.PositionBinding.Register(gameObject.transform);
                }
                if (value.valueId is string valueId)
                {
                    renderer.gameObjectsByValueId[valueId] = gameObject;
                    if (sortPoint is not null)
                        renderer.RegisterSortingGroup(valueId, sortPoint.Content);
                }
            }
        }

        /// <summary>
        /// A grouped object's pivot. The object's own transform carries the
        /// Unity <c>SortingGroup</c> and sits at the authored sort point, and the
        /// <c>Content</c> beneath it cancels that offset, so moving the point
        /// re-sorts the group without moving any art. The object's authored
        /// collider is measured from the placement corner, so it cancels the
        /// offset too. A Rigidbody2D or NavMeshAgent added to the object
        /// therefore moves its sort point, the feet a hand-built prefab pivots on.
        /// </summary>
        private sealed class SortPointPair
        {
            private readonly NeoTileGridRenderer renderer;
            private readonly INeoSortingGroupSource source;
            private INeoSortingGroup? group;
            private NeoMemberClass? groupNode;
            private BoxCollider2D? collider;
            private Vector2 colliderOffset;

            public SortPointPair(
                NeoTileGridRenderer renderer,
                INeoSortingGroupSource source,
                INeoSortingGroup group,
                Transform content)
            {
                this.renderer = renderer;
                this.source = source;
                this.group = group;
                Content = content;
                // The contract exposes no member key, so writes match by node.
                groupNode = (group as NeoGeneratedClassValue)?.BackingNode;
                Point = renderer.CellOffsetToLocalPosition(group.SortPoint);
                content.localPosition = -Point;
            }

            public Transform Content
            {
                get;
            }

            /// <summary>The sort point last applied, in the object's local units.</summary>
            public Vector3 Point
            {
                get; private set;
            }

            /// <summary>Measures the object's authored collider from the placement corner.</summary>
            public void Anchor(BoxCollider2D authored)
            {
                collider = authored;
                colliderOffset = authored.offset;
                authored.offset = colliderOffset - (Vector2)Point;
            }

            /// <summary>
            /// Whether a change reported to the owner can move the point: the
            /// group node itself or one of its leaves, or any change once
            /// assigning a new group has disposed that node. With no group, or
            /// a group without a backing node, no change can be ruled out.
            /// </summary>
            public bool IsGroupChange(NeoMember changed) =>
                groupNode is null or { isDisposed: true }
                || ReferenceEquals(changed, groupNode)
                || ReferenceEquals(changed.parent, groupNode);

            /// <summary>
            /// Re-reads the point and cancels it under the object, skipped when
            /// it equals the last one applied or the object is already
            /// destroyed. The caller moves the object itself. The pair re-reads
            /// the owner's group when it has none, or when its node was
            /// disposed (a new group was assigned) or went null; with no group
            /// it keeps the last point.
            /// </summary>
            public void Apply()
            {
                if (Content == null)
                    return;
                if (group is null
                    || groupNode is { isDisposed: true } or { value: null or { value: null } })
                {
                    group = source.SortingGroup;
                    groupNode = (group as NeoGeneratedClassValue)?.BackingNode;
                }
                if (group is null)
                    return;
                var point = renderer.CellOffsetToLocalPosition(group.SortPoint);
                if (point == Point)
                    return;
                Content.localPosition = -point;
                if (collider != null)
                    collider.offset = colliderOffset - (Vector2)point;
                Point = point;
            }
        }

        /// <summary>
        /// Tracks one nested value's position and rotation, including a leaf sprite's live center
        /// and each rendered transform's fixed tile-cell offset. Animation writes update only this
        /// value's transforms, once per applied frame, before playback returns.
        /// A nested value that carries a sorting group sits at its live sort
        /// point.
        /// </summary>
        private sealed class NestedObjectPositionBinding : IDisposable
        {
            private readonly NeoTileGridRenderer renderer;
            private readonly INeoWorldObjectValue value;
            private readonly INeoSpriteObjectValue? centeredSprite;
            private readonly SortPointPair? sortPoint;
            private readonly List<(Transform Transform, Vector3 Anchor)> targets = new();
            private readonly IDisposable subscription;
            private Vector3 applied;
            private Quaternion appliedRotation;
            private bool disposed;

            public NestedObjectPositionBinding(
                NeoTileGridRenderer renderer,
                INeoWorldObjectValue value,
                NeoGeneratedClassValue generated,
                SortPointPair? sortPoint,
                Action<NeoGeneratedClassValue, NeoMember> instanceChanged)
            {
                this.renderer = renderer;
                this.value = value;
                centeredSprite = value is INeoSpriteObjectValue sprite && IsLeafSprite(sprite) ? sprite : null;
                this.sortPoint = sortPoint;
                appliedRotation = RotationOf(value);
                applied = Pivot(appliedRotation);
                Action refresh = Refresh;
                subscription = generated.WatchAnyChange((owner, changed, _) =>
                {
                    // A getter's change is raised on this value alone, where a
                    // write bubbles to the placement, so it is passed on. A
                    // sprite passes on all of its changes, so the placement
                    // re-reads only that sprite rather than every one.
                    if (changed is NeoMemberNSProperty || value is INeoSpriteObjectValue)
                        instanceChanged(owner, changed);
                    // Descendant writes bubble to composition owners. Refresh for
                    // the owner's placement or sprite geometry, or its replacement.
                    // Only the group's own writes can move the sort point.
                    if (ReferenceEquals(changed, owner.BackingNode)
                        || (sortPoint is not null && sortPoint.IsGroupChange(changed))
                        || owner.BackingNode.HoldsChildAt("Position", changed)
                        || owner.BackingNode.HoldsChildAt("Rotation", changed)
                        || owner.BackingNode.HoldsChildAt("Size", changed)
                        || (centeredSprite is not null && (owner.BackingNode.HoldsChildAt("Sprite", changed)
                            || owner.BackingNode.HoldsChildAt("FlipX", changed)
                            || owner.BackingNode.HoldsChildAt("FlipY", changed))))
                        generated.Client.RefreshAnimationRendering(refresh);
                });
            }

            public void Register(Transform target) =>
                targets.Add((target, target.localPosition - applied));

            private Vector3 Pivot(Quaternion rotation) =>
                renderer.CellOffsetToLocalPosition(value.Position) + rotation * ((sortPoint?.Point ?? Vector3.zero)
                + (centeredSprite is not null
                    ? SpritePlacementOffset(centeredSprite, renderer.cellSize) : Vector3.zero));

            public void Refresh()
            {
                if (disposed)
                    return;
                sortPoint?.Apply();
                var rotation = RotationOf(value);
                var position = Pivot(rotation);
                bool turned = !rotation.Equals(appliedRotation);
                if (position == applied && !turned)
                    return;
                foreach (var target in targets)
                {
                    if (target.Transform == null)
                        continue;
                    target.Transform.localPosition = target.Anchor + position;
                    if (turned)
                        target.Transform.localRotation = rotation;
                }
                applied = position;
                appliedRotation = rotation;
            }

            public void Dispose()
            {
                disposed = true;
                subscription.Dispose();
            }
        }

        /// <summary>
        /// Everything an instance's GameObject hierarchy was built from, in
        /// build order. What the renderer already keeps live (positions, rotations, sort
        /// points, sprite sizes, art, flips, sorting offsets, visibility, colliders) is left out, so
        /// a change that leaves this shape intact updates the existing
        /// GameObject instead of rebuilding it. Value ids are included because
        /// a retarget keeps the wrapper but moves the id TryGetGameObject is
        /// registered under.
        /// </summary>
        private sealed class RenderedObjectShape
        {
            private static readonly object CompositionEnd = new();

            private readonly List<object?> parts = new();

            public RenderedObjectShape(
                IReadOnlyNeoObjectLayerRuntime layer,
                INeoValueReference value,
                SortPointPair? sortPoint)
            {
                SortPoint = sortPoint;
                parts.Add(layer);
                parts.Add(value);
                parts.Add(value.valueId);
                AddSortingGroup(value);
                AddComposition(value, new HashSet<string>(), 0);
            }

            /// <summary>The root's sort point pair, or null when it is ungrouped.</summary>
            public SortPointPair? SortPoint
            {
                get;
            }

            public bool Matches(RenderedObjectShape other)
            {
                if (parts.Count != other.parts.Count)
                    return false;
                for (int i = 0; i < parts.Count; i++)
                {
                    object? left = parts[i];
                    object? right = other.parts[i];
                    if (ReferenceEquals(left, right))
                        continue;
                    // Values compare by value; every other reference is an
                    // identity the built hierarchy is bound to.
                    if (left is null || right is null
                        || !(left is string || left.GetType().IsValueType)
                        || !left.Equals(right))
                        return false;
                }
                return true;
            }

            // Mirrors RenderObjectComposition.
            private void AddComposition(
                INeoValueReference value,
                HashSet<string> visitedValueIds,
                int depth)
            {
                if (depth > NeoReadOnlyTileGridPrimitive.MaxCompositionDepth)
                    return;
                if (value is not INeoObjectCompositionSource composition)
                    return;
                var valueId = value.valueId;
                var hasValueId = !string.IsNullOrEmpty(valueId);
                if (hasValueId && !visitedValueIds.Add(valueId!))
                    return;
                foreach (var child in composition.Children)
                {
                    if (child != null)
                        AddChild(child, visitedValueIds, depth);
                }
                if (hasValueId)
                    visitedValueIds.Remove(valueId!);
                parts.Add(CompositionEnd);
            }

            // Mirrors RenderObjectChild.
            private void AddChild(
                INeoWorldObjectValue child,
                HashSet<string> visitedValueIds,
                int depth)
            {
                parts.Add(child);
                parts.Add(child.valueId);
                if (child is INeoTileLayerLinkValue or INeoObjectLayerLinkValue)
                    return;
                parts.Add(child.Name);
                if (child is INeoSpriteObjectValue sprite)
                {
                    if (IsLeafSprite(sprite))
                        return;
                }
                AddSortingGroup(child);
                AddComposition(child, visitedValueIds, depth + 1);
            }

            private void AddSortingGroup(INeoValueReference value) =>
                parts.Add(value is INeoSortingGroupSource { SortingGroup: { } group } ? group.SortAtRoot : null);
        }

        /// <summary>
        /// One rendered GameObject and the value whose <c>Collider</c> it
        /// mirrors. The value model is the single source of truth for the
        /// collider, so an animation that sets it for a few frames and clears
        /// it again enables and disables one <see cref="BoxCollider2D"/>
        /// instead of rebuilding the object. The component is added the first
        /// time the value carries a collider, and disabled while it carries none.
        /// </summary>
        private sealed class RenderedObjectCollider
        {
            private readonly GameObject host;
            private readonly INeoColliderSource source;
            private readonly Vector2 origin;
            private readonly INeoSpriteObjectValue? centeredSprite;
            private Vector2 appliedOrigin;
            private Vector2 appliedScale;
            private readonly SortPointPair? sortPoint;
            private BoxCollider2D? collider;
            private NeoBoxColliderSpec? applied;

            /// <param name="origin">
            /// The value's origin corner in the host's local units. Authored
            /// offsets are measured from it; a sprite's GameObject sits at its
            /// center instead.
            /// </param>
            public RenderedObjectCollider(
                GameObject host,
                INeoColliderSource source,
                Vector2 origin,
                SortPointPair? sortPoint, INeoSpriteObjectValue? centeredSprite = null)
            {
                this.centeredSprite = centeredSprite;
                this.host = host;
                this.source = source;
                this.origin = origin;
                this.sortPoint = sortPoint;
            }

            public INeoColliderSource Source => source;

            /// <summary>Whether a change to its source awaits the next sync.</summary>
            public bool Marked
            {
                get; set;
            }

            /// <summary>The component, once the value first carried a collider.</summary>
            public BoxCollider2D? Collider => collider;

            /// <summary>Re-reads the value's collider, skipped when it is unchanged.</summary>
            public void Sync(float cellSize)
            {
                NeoBoxColliderSpec? spec = TryResolveObjectColliderSpec(source, out var resolved)
                    ? resolved
                    : null;
                var currentOrigin = centeredSprite is null ? origin
                    : -(Vector2)SpritePlacementOffset(centeredSprite, cellSize);
                if (host == null)
                    return;
                Vector2 scale = centeredSprite is null ? Vector2.one : (Vector2)host.transform.localScale;
                if (Nullable.Equals(spec, applied) && currentOrigin == appliedOrigin && scale == appliedScale)
                    return;
                applied = spec;
                appliedOrigin = currentOrigin;
                appliedScale = scale;
                if (spec is not { } next)
                {
                    if (collider != null)
                        collider.enabled = false;
                    return;
                }
                if (collider == null)
                    collider = host.AddComponent<BoxCollider2D>();
                // Sprite geometry scales the host to fit its cell span. Collider
                // dimensions are already in cell units, so cancel that art scale.
                collider.size = next.Size * cellSize / scale;
                collider.offset = (next.Offset * cellSize + currentOrigin) / scale;
                collider.isTrigger = next.IsTrigger;
                collider.enabled = true;
                // Grouped content sits under the sort point, so the point cancels the offset.
                sortPoint?.Anchor(collider);
            }
        }

        /// <summary>
        /// One rendered <see cref="SpriteRenderer"/> and the sprite-object
        /// value it draws. P48 §11.1 needs an equip — a Session write that
        /// re-resolves a segment track's art — to reach the screen on the next
        /// applied frame, and before P48 the only assignment of
        /// <c>renderer.sprite</c> happened at spawn.
        /// </summary>
        private sealed class RenderedObjectSprite
        {
            public RenderedObjectSprite(
                INeoSpriteObjectValue value,
                SpriteRenderer renderer,
                Vector3 cellSpan,
                BoxCollider2D? boundsCollider,
                int baseSortingOrder, bool followsPosition)
            {
                FollowsPosition = followsPosition;
                Value = value;
                Renderer = renderer;
                CellSpan = cellSpan;
                BoundsCollider = boundsCollider;
                BaseSortingOrder = baseSortingOrder;
            }

            public INeoSpriteObjectValue Value
            {
                get;
            }
            public SpriteRenderer Renderer
            {
                get;
            }
            public bool FollowsPosition
            {
                get;
            }
            public Vector3 CellSpan
            {
                get; set;
            }
            public BoxCollider2D? BoundsCollider
            {
                get;
            }
            public int BaseSortingOrder
            {
                get;
            }
            /// <summary>Whether a change to its value awaits the next sync.</summary>
            public bool Marked
            {
                get; set;
            }
        }

        private sealed class TileLayerTargetRegistration
        {
            public TileLayerTargetRegistration(
                NeoTileGridRenderer renderer,
                IReadOnlyNeoTileLayerRuntime layer,
                INeoTileGridContent? content,
                NeoTileLayerRenderTarget target,
                INeoTileLayerRenderTargetProvider? provider)
            {
                Renderer = renderer;
                Layer = layer;
                Content = content;
                Target = target;
                Provider = provider;
            }

            public NeoTileGridRenderer Renderer
            {
                get;
            }
            public IReadOnlyNeoTileLayerRuntime Layer
            {
                get;
            }
            public INeoTileGridContent? Content
            {
                get;
            }
            public NeoTileLayerRenderTarget Target
            {
                get;
            }
            public INeoTileLayerRenderTargetProvider? Provider
            {
                get;
            }
            public Dictionary<int, Tilemap>? AdditionalMaps
            {
                get; set;
            }

            public Vector3Int[] BatchPositions = Array.Empty<Vector3Int>();
            public TileBase[] BatchTiles = Array.Empty<TileBase>();
            public bool HalfOffset;
            public bool UsesCorners;
            public bool HasOtherRules;
            public Dictionary<Tilemap, Tilemap>? FringeMaps;
            // Set only for offset layers: the culling padding before sprites.
            public Vector3? CullingFloor;

            public bool DidNotifyDestroying
            {
                get; set;
            }
            public bool DidNotifyDestroyed
            {
                get; set;
            }
            public NeoTileLayerRenderTargetDestroyReason DestroyReason
            {
                get; set;
            }
        }

        private sealed class ReferenceComparer<T> : IEqualityComparer<T>
            where T : class
        {
            public static readonly ReferenceComparer<T> Instance = new();

            public bool Equals(T? left, T? right) => ReferenceEquals(left, right);

            public int GetHashCode(T value) => RuntimeHelpers.GetHashCode(value);
        }


        public NeoTileGridLifecycle? Lifecycle
        {
            get; set;
        }

        public Grid UnityGrid => EnsureGrid();

        public NeoAssetDatabase? AssetDatabase
        {
            get => assetDatabase;
            set => assetDatabase = value;
        }

        public float CellSize
        {
            get => cellSize;
            set => cellSize = Mathf.Max(0.0001f, value);
        }

        public bool ClearBeforeRender
        {
            get => clearBeforeRender;
            set => clearBeforeRender = value;
        }

        public bool RenderObjects
        {
            get => renderObjects;
            set => renderObjects = value;
        }

        public bool AddSpriteBoundsColliders
        {
            get => addSpriteBoundsColliders;
            set => addSpriteBoundsColliders = value;
        }

        public bool IsLiveSynced => liveSession != null;

        public INeoTileGridContent? CurrentContent => currentContent;

        public void Render(object generatedGridContent)
        {
            if (generatedGridContent == null)
            {
                throw new ArgumentNullException(nameof(generatedGridContent));
            }

            if (generatedGridContent is not INeoTileGridContent content)
            {
                throw new ArgumentException(
                    "Generated grid content must implement INeoTileGridContent.",
                    nameof(generatedGridContent));
            }

            Render(content);
        }

        public Awaitable RenderAsync(
            object generatedGridContent,
            NeoTileGridRenderOptions? options = null)
        {
            if (generatedGridContent == null)
            {
                throw new ArgumentNullException(nameof(generatedGridContent));
            }

            if (generatedGridContent is not INeoTileGridContent content)
            {
                throw new ArgumentException(
                    "Generated grid content must implement INeoTileGridContent.",
                    nameof(generatedGridContent));
            }

            return RenderAsync(content, options);
        }

        public void Render(INeoTileGridContent content)
        {
            if (content == null)
                throw new ArgumentNullException(nameof(content));

            CancelInFlightRender();
            StopLiveSync();
            RenderOneShot(
                content.Primitive,
                content.TileLayersInOrder,
                content.ObjectLayersInOrder,
                content);
            currentContent = content;
            StartLiveSync(content);
        }

        /// <summary>
        /// Renders the content over multiple frames. A new render on this renderer
        /// supersedes an in-flight one: the newest call wins and the superseded call
        /// observes <see cref="OperationCanceledException"/>, so callers never need
        /// their own generation counters.
        /// </summary>
        public async Awaitable RenderAsync(
            INeoTileGridContent content,
            NeoTileGridRenderOptions? options = null)
        {
            if (content == null)
                throw new ArgumentNullException(nameof(content));

            options ??= new NeoTileGridRenderOptions();
            StopLiveSync();
            var renderScope = BeginRenderScope(options.CancellationToken);
            var renderTargets = activeRenderTargets!;
            try
            {
                await RenderOneShotAsync(
                    content.Primitive,
                    content.TileLayersInOrder,
                    content.ObjectLayersInOrder,
                    content,
                    renderTargets,
                    options,
                    renderScope.Token);
                currentContent = content;
                if (options.LiveSync)
                {
                    StartLiveSync(content);
                }
            }
            finally
            {
                EndRenderScope(renderScope);
            }
        }

        public void Render(
            NeoReadOnlyTileGridPrimitive primitive,
            IEnumerable<IReadOnlyNeoTileLayerRuntime> tileLayers,
            IEnumerable<IReadOnlyNeoObjectLayerRuntime>? objectLayers = null)
        {
            CancelInFlightRender();
            StopLiveSync();
            currentContent = null;
            RenderOneShot(primitive, tileLayers, objectLayers, null);
        }

        private void RenderOneShot(
            NeoReadOnlyTileGridPrimitive primitive,
            IEnumerable<IReadOnlyNeoTileLayerRuntime> tileLayers,
            IEnumerable<IReadOnlyNeoObjectLayerRuntime>? objectLayers,
            INeoTileGridContent? content)
        {
            if (primitive == null)
                throw new ArgumentNullException(nameof(primitive));
            if (tileLayers == null)
                throw new ArgumentNullException(nameof(tileLayers));

            var grid = EnsureGrid();
            var createdTargets = new List<TileLayerTargetRegistration>();
            try
            {
                bool clientChanged = TileCacheBelongsToAnotherClient(primitive.Client);
                if (clearBeforeRender || clientChanged)
                    TearDownRendered(grid.transform, NeoTileLayerRenderTargetDestroyReason.Replaced);
                // Set after the clear, so its despawn hooks resolve links
                // through the primitive that drew them.
                renderedPrimitive = primitive;
                EnsureTileCacheClient(primitive.Client);

                int sortingOrder = 0;
                foreach (var layer in tileLayers)
                {
                    var registration = CreateTileLayerTarget(
                        grid.transform,
                        layer,
                        content,
                        sortingOrder++ * FallbackSortingOrderStride);
                    createdTargets.Add(registration);
                    var tilemap = registration.Target.Tilemap;
                    registration.Provider?.OnRenderTargetCreated(
                        CreateTargetContext(registration));
                    Lifecycle?.OnTileLayerCreated(new NeoTileLayerContext(this, layer, tilemap));
                    var snapshot = NeoWorldLayerRuntimeSupport.GetRenderSnapshot(layer);
                    var renderedTiles = new Dictionary<Vector2Int, TileBase>(snapshot.Winners.Count);
                    var cells = new Vector3Int[snapshot.Winners.Count];
                    var tiles = new TileBase[cells.Length];
                    int count = 0;
                    foreach (var tile in snapshot.Winners)
                    {
                        var tileBase = TileBaseFor(tile.Tile);
                        if (tileBase == null)
                            continue;
                        EnsureSortingOrders(registration, tileBase);
                        cells[count] = (Vector3Int)tile.Cell;
                        tiles[count++] = tileBase;
                        renderedTiles[tile.Cell] = tileBase;
                    }
                    renderedTilesByLayerId[layer.LayerId] = renderedTiles;
                    if (registration.UsesCorners)
                    {
                        count = 0;
                        var map = tilemap;
                        foreach (var entry in CornerTiles(registration, renderedTiles))
                        {
                            if (entry.tile is null)
                                continue;
                            if (!ReferenceEquals(map, entry.map) || count == cells.Length)
                            {
                                SetTileBatch(map, cells, tiles, count);
                                count = 0;
                                map = entry.map;
                            }
                            cells[count] = (Vector3Int)entry.cell;
                            tiles[count++] = entry.tile;
                        }
                        SetTileBatch(map, cells, tiles, count);
                    }
                    else
                        SetTileBatch(tilemap, cells, tiles, count);
                    if (!registration.UsesCorners && registration.AdditionalMaps != null)
                    {
                        var ordered = new TileBase[count];
                        foreach (var pair in registration.AdditionalMaps)
                        {
                            for (int i = 0; i < count; i++)
                                ordered[i] = OrderedTile(tiles[i], pair.Key);
                            SetTileBatch(pair.Value, cells, ordered, count);
                        }
                    }
                    CompressBounds(registration);
                    UpdateChunkCulling(registration);
                    registration.Provider?.OnInitiallyRendered(
                        CreateTargetContext(registration));
                }

                if (renderObjects && objectLayers != null)
                {
                    foreach (var layer in objectLayers)
                    {
                        objectLayersByLayerId[layer.LayerId] = layer;
                        var root = CreateObjectLayerRoot(grid.transform, layer);
                        Lifecycle?.OnObjectLayerCreated(new NeoObjectLayerContext(this, layer, root));
                        var layerFallbackSortingOrder =
                            sortingOrder++ * FallbackSortingOrderStride;
                        objectLayerFallbackSortingOrdersByLayerId[layer.LayerId] =
                            layerFallbackSortingOrder;
                        foreach (var obj in NeoWorldLayerRuntimeSupport.GetObjects(layer))
                        {
                            if (!ShouldRenderObjectInstance(layer, obj))
                                continue;
                            SpawnObject(root.transform, layer, obj, layerFallbackSortingOrder);
                        }
                    }
                }

                Lifecycle?.OnGridLoaded(new NeoTileGridLoadedContext(this, primitive));
            }
            catch
            {
                DestroyTileTargets(
                    createdTargets,
                    NeoTileLayerRenderTargetDestroyReason.RenderCancelled);
                throw;
            }
        }

        /// <summary>
        /// Renders the layers over multiple frames. A new render on this renderer
        /// supersedes an in-flight one: the newest call wins and the superseded call
        /// observes <see cref="OperationCanceledException"/>, so callers never need
        /// their own generation counters.
        /// </summary>
        public async Awaitable RenderAsync(
            NeoReadOnlyTileGridPrimitive primitive,
            IEnumerable<IReadOnlyNeoTileLayerRuntime> tileLayers,
            IEnumerable<IReadOnlyNeoObjectLayerRuntime>? objectLayers = null,
            NeoTileGridRenderOptions? options = null)
        {
            options ??= new NeoTileGridRenderOptions();
            StopLiveSync();
            currentContent = null;
            var renderScope = BeginRenderScope(options.CancellationToken);
            var renderTargets = activeRenderTargets!;
            try
            {
                await RenderOneShotAsync(
                    primitive,
                    tileLayers,
                    objectLayers,
                    null,
                    renderTargets,
                    options,
                    renderScope.Token);
            }
            finally
            {
                EndRenderScope(renderScope);
            }
        }

        /// <summary>
        /// Cancels the render scope of any in-flight <c>RenderAsync</c>. The superseded
        /// call still owns (and disposes) its own scope; targets it already created are
        /// rolled back here before the replacement render begins.
        /// </summary>
        private void CancelInFlightRender()
        {
            var inFlight = activeRenderCancellation;
            if (inFlight == null)
                return;
            var targets = activeRenderTargets;
            activeRenderCancellation = null;
            activeRenderTargets = null;
            inFlight.Cancel();
            if (targets != null)
            {
                DestroyTileTargets(
                    targets,
                    NeoTileLayerRenderTargetDestroyReason.RenderCancelled);
            }
        }

        private CancellationTokenSource BeginRenderScope(CancellationToken callerToken)
        {
            CancelInFlightRender();
            var renderScope = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
            activeRenderCancellation = renderScope;
            activeRenderTargets = new List<TileLayerTargetRegistration>();
            return renderScope;
        }

        private void EndRenderScope(CancellationTokenSource renderScope)
        {
            if (activeRenderCancellation == renderScope)
            {
                activeRenderCancellation = null;
                activeRenderTargets = null;
            }
            renderScope.Dispose();
        }

        private async Awaitable RenderOneShotAsync(
            NeoReadOnlyTileGridPrimitive primitive,
            IEnumerable<IReadOnlyNeoTileLayerRuntime> tileLayers,
            IEnumerable<IReadOnlyNeoObjectLayerRuntime>? objectLayers,
            INeoTileGridContent? content,
            List<TileLayerTargetRegistration> renderScopeTargets,
            NeoTileGridRenderOptions options,
            CancellationToken token)
        {
            if (primitive == null)
                throw new ArgumentNullException(nameof(primitive));
            if (tileLayers == null)
                throw new ArgumentNullException(nameof(tileLayers));

            token.ThrowIfCancellationRequested();

            if (options.YieldBeforeRender)
            {
                await YieldNextFrameAsync(token);
            }

            var frameBudget = System.Diagnostics.Stopwatch.StartNew();
            // SetTiles is synchronous. At 1 ms, cap each submission at 128
            // writes. Larger budgets can use batches of up to 512.
            double budget = 0;
            int limit = 0;
            int batchSize = 0;
            var cells = Array.Empty<Vector3Int>();
            var tiles = Array.Empty<TileBase>();
            int count = 0;

            void RefreshTileBudget()
            {
                budget = options.NormalizedMaxMillisecondsPerFrame;
                // Keep buffered cells intact until the next flush. It can split
                // them across submissions if the new budget is smaller.
                batchSize = Math.Min(limit, (int)Math.Max(1, Math.Min(512, budget * 128)));
            }
            void ResizeBatch()
            {
                if (batchSize == cells.Length)
                    return;
                cells = new Vector3Int[batchSize];
                tiles = new TileBase[batchSize];
            }

            int tilesThisFrame = 0;
            int objectsThisFrame = 0;
            async Awaitable YieldRenderFrameAsync()
            {
                await YieldNextFrameAsync(token);
                frameBudget.Restart();
                RefreshTileBudget();
                tilesThisFrame = 0;
                objectsThisFrame = 0;
            }

            bool BatchFull() => count >= batchSize || count == cells.Length || tilesThisFrame + count >= limit;

            double lastSubmission = 0;

            async Awaitable FlushAsync(Tilemap map)
            {
                int offset = 0;
                var pendingCells = cells;
                var pendingTiles = tiles;
                while (offset < count)
                {
                    token.ThrowIfCancellationRequested();
                    // Reserve the last submission's cost, but don't let a
                    // single slow sample waste most of the next frame.
                    double elapsed = frameBudget.Elapsed.TotalMilliseconds;
                    if (elapsed >= budget || (elapsed > budget / 2 && elapsed + lastSubmission > budget))
                    {
                        await YieldRenderFrameAsync();
                        elapsed = 0;
                    }
                    ResizeBatch();
                    int size = Math.Min(batchSize, count - offset);
                    if (pendingCells != cells)
                    {
                        Array.Copy(pendingCells, offset, cells, 0, size);
                        Array.Copy(pendingTiles, offset, tiles, 0, size);
                    }
                    SetTileBatch(map, cells, tiles, size);
                    lastSubmission = frameBudget.Elapsed.TotalMilliseconds - elapsed;
                    tilesThisFrame += size;
                    offset += size;
                }
                count = 0;
            }

            var grid = EnsureGrid();
            var createdTargets = new List<TileLayerTargetRegistration>();
            try
            {
                bool clientChanged = TileCacheBelongsToAnotherClient(primitive.Client);
                if (clearBeforeRender || clientChanged)
                {
                    bool needsDestroyFrame = grid.transform.childCount > 0
                        || tileTargetsByLayerId.Count > 0;
                    TearDownRendered(grid.transform, NeoTileLayerRenderTargetDestroyReason.Replaced);
                    renderedPrimitive = primitive;
                    EnsureTileCacheClient(primitive.Client);
                    if (needsDestroyFrame)
                        await YieldRenderFrameAsync();
                }
                else
                {
                    renderedPrimitive = primitive;
                    EnsureTileCacheClient(primitive.Client);
                }

                int sortingOrder = 0;
                foreach (var layer in tileLayers)
                {
                    token.ThrowIfCancellationRequested();
                    if (frameBudget.Elapsed.TotalMilliseconds >= options.NormalizedMaxMillisecondsPerFrame)
                        await YieldRenderFrameAsync();
                    var registration = CreateTileLayerTarget(
                        grid.transform,
                        layer,
                        content,
                        sortingOrder++ * FallbackSortingOrderStride);
                    createdTargets.Add(registration);
                    renderScopeTargets.Add(registration);
                    var tilemap = registration.Target.Tilemap;
                    registration.Provider?.OnRenderTargetCreated(
                        CreateTargetContext(registration));
                    Lifecycle?.OnTileLayerCreated(new NeoTileLayerContext(this, layer, tilemap));
                    token.ThrowIfCancellationRequested();

                    limit = options.NormalizedMaxTilesPerFrame;
                    RefreshTileBudget();
                    ResizeBatch();
                    var projections = RenderTiles(layer, out int cellCount);
                    var renderedTiles = new Dictionary<Vector2Int, TileBase>(cellCount);
                    lastSubmission = 0;

                    foreach (var tile in projections)
                    {
                        token.ThrowIfCancellationRequested();
                        if (tilesThisFrame >= limit || frameBudget.Elapsed.TotalMilliseconds >= budget)
                            await YieldRenderFrameAsync();
                        var tileBase = tile.Cached ?? TileBaseFor(tile.Value!);
                        if (tileBase == null)
                            continue;

                        EnsureSortingOrders(registration, tileBase);
                        renderedTiles[tile.Cell] = tileBase;
                        if (registration.HalfOffset)
                            continue;
                        cells[count] = (Vector3Int)tile.Cell;
                        tiles[count++] = tileBase;
                        if (BatchFull())
                            await FlushAsync(tilemap);
                    }
                    if (registration.HalfOffset)
                    {
                        var map = tilemap;
                        foreach (var entry in CornerTiles(registration, renderedTiles))
                        {
                            token.ThrowIfCancellationRequested();
                            if (entry.tile is not null && (!ReferenceEquals(map, entry.map) || BatchFull()))
                            {
                                await FlushAsync(map);
                                map = entry.map;
                            }
                            if (tilesThisFrame >= limit || frameBudget.Elapsed.TotalMilliseconds >= budget)
                                await YieldRenderFrameAsync();
                            if (entry.tile is null)
                                continue;
                            cells[count] = (Vector3Int)entry.cell;
                            tiles[count++] = entry.tile;
                        }
                        await FlushAsync(map);
                    }
                    else
                        await FlushAsync(tilemap);

                    // A late order needs all earlier neighbors too. Stream the
                    // resolved cells under the same budget, without rehydrating
                    // the grid or issuing an unbounded backfill.
                    if (!registration.HalfOffset && registration.AdditionalMaps != null)
                    {
                        foreach (var pair in registration.AdditionalMaps)
                        {
                            foreach (var tile in renderedTiles)
                            {
                                token.ThrowIfCancellationRequested();
                                if (tilesThisFrame >= limit || frameBudget.Elapsed.TotalMilliseconds >= budget)
                                    await YieldRenderFrameAsync();
                                cells[count] = (Vector3Int)tile.Key;
                                tiles[count++] = OrderedTile(tile.Value, pair.Key);
                                if (BatchFull())
                                    await FlushAsync(pair.Value);
                            }
                            await FlushAsync(pair.Value);
                        }
                    }

                    CompressBounds(registration);
                    UpdateChunkCulling(registration);
                    renderedTilesByLayerId[layer.LayerId] = renderedTiles;
                    registration.Provider?.OnInitiallyRendered(
                        CreateTargetContext(registration));
                }

                if (renderObjects && objectLayers != null)
                {
                    foreach (var layer in objectLayers)
                    {
                        token.ThrowIfCancellationRequested();
                        if (frameBudget.Elapsed.TotalMilliseconds >= options.NormalizedMaxMillisecondsPerFrame)
                            await YieldRenderFrameAsync();
                        objectLayersByLayerId[layer.LayerId] = layer;
                        var root = CreateObjectLayerRoot(grid.transform, layer);
                        Lifecycle?.OnObjectLayerCreated(new NeoObjectLayerContext(this, layer, root));
                        var layerFallbackSortingOrder =
                            sortingOrder++ * FallbackSortingOrderStride;
                        objectLayerFallbackSortingOrdersByLayerId[layer.LayerId] =
                            layerFallbackSortingOrder;
                        foreach (var obj in NeoWorldLayerRuntimeSupport.GetObjects(layer))
                        {
                            token.ThrowIfCancellationRequested();
                            if (objectsThisFrame >= options.NormalizedMaxObjectsPerFrame
                                || frameBudget.Elapsed.TotalMilliseconds >= options.NormalizedMaxMillisecondsPerFrame)
                                await YieldRenderFrameAsync();
                            if (!ShouldRenderObjectInstance(layer, obj))
                                continue;
                            SpawnObject(root.transform, layer, obj, layerFallbackSortingOrder);
                            objectsThisFrame++;
                        }
                    }
                }

                token.ThrowIfCancellationRequested();
                Lifecycle?.OnGridLoaded(new NeoTileGridLoadedContext(this, primitive));
            }
            catch
            {
                DestroyTileTargets(
                    createdTargets,
                    NeoTileLayerRenderTargetDestroyReason.RenderCancelled);
                throw;
            }
        }

        public void Clear()
        {
            CancelInFlightRender();
            StopLiveSync();
            TearDownRendered(EnsureGrid().transform, NeoTileLayerRenderTargetDestroyReason.RendererCleared, forgetContent: true);
            ClearTileBaseCache();
        }

        public void StopLiveSync()
        {
            var session = liveSession;
            if (session == null)
                return;
            liveSession = null;
            session.Dispose();
        }

        private void OnDestroy()
        {
            CancelInFlightRender();
            StopLiveSync();
            TearDownRendered(null, NeoTileLayerRenderTargetDestroyReason.RendererDestroyed);
            ClearTileBaseCache();
        }

        /// <summary>
        /// The GameObject this renderer drew a value into: a world object's
        /// own GameObject, or the Tilemap or object layer root a layer link
        /// flattens into.
        /// </summary>
        internal bool TryGetGameObject(string valueId, bool isLink, [NotNullWhen(true)] out GameObject? gameObject)
        {
            if (gameObjectsByValueId.TryGetValue(valueId, out gameObject) && gameObject != null)
                return true;
            gameObject = null;
            if (!isLink
                || renderedPrimitive is null
                || !renderedPrimitive.LookupCache.TryGetLinkLayer(valueId, out var layerId, out bool isTileLayer))
                return false;
            if (isTileLayer)
            {
                if (tileTargetsByLayerId.TryGetValue(layerId, out var registration) && registration.Target.Tilemap != null)
                    gameObject = registration.Target.Tilemap.gameObject;
            }
            else if (objectLayerRootsByLayerId.TryGetValue(layerId, out var root) && root != null)
            {
                gameObject = root;
            }
            return gameObject != null;
        }

        /// <summary>
        /// Looks up the root GameObject this renderer created for an object instance.
        /// False when the instance hasn't been rendered (unknown id, vetoed by
        /// <see cref="NeoTileGridLifecycle.ShouldRenderObject"/>, or already despawned).
        /// </summary>
        public bool TryGetObjectRoot(NeoObjectInstanceId instanceId, out GameObject root)
        {
            if (objectRootsByInstanceId.TryGetValue(instanceId, out var rendered) && rendered != null)
            {
                root = rendered;
                return true;
            }

            root = null!;
            return false;
        }

        /// <summary>
        /// Looks up the root GameObject for the first rendered object whose
        /// generated info is <typeparamref name="TInfo"/> — the presentation-side
        /// counterpart of <c>content.GetObject&lt;TInfo&gt;()</c> (e.g. binding a
        /// camera to the SDK-created PlayerSpawnObject). False when no such
        /// instance is rendered.
        /// </summary>
        public bool TryGetObjectRoot<TInfo>(out GameObject root, out TInfo info)
            where TInfo : class
        {
            var content = currentContent;
            if (content != null)
            {
                foreach (var layer in content.ObjectLayersInOrder)
                {
                    foreach (var instance in NeoWorldLayerRuntimeSupport.GetObjects(layer))
                    {
                        if (instance.Info is not TInfo typed)
                            continue;
                        if (!TryGetObjectRoot(instance.InstanceId, out root))
                            continue;
                        info = typed;
                        return true;
                    }
                }
            }

            root = null!;
            info = null!;
            return false;
        }

        private bool ShouldRenderObjectInstance(
            IReadOnlyNeoObjectLayerRuntime layer,
            NeoObjectProjection instance)
        {
            var lifecycle = Lifecycle;
            if (lifecycle == null)
                return true;
            return lifecycle.ShouldRenderObject(new NeoObjectRenderContext(this, layer, instance.Object));
        }

        public bool TryClearTile(string layerId, Vector2Int cell)
        {
            if (string.IsNullOrEmpty(layerId))
                return false;
            if (!tileTargetsByLayerId.TryGetValue(layerId, out var registration) || registration.Target.Tilemap == null)
            {
                return false;
            }

            var position = new Vector3Int(cell.x, cell.y, 0);
            var tilemap = registration.Target.Tilemap;
            var previous = tilemap.GetTile(position);
            if (previous == null)
                return true;

            if (renderedTilesByLayerId.TryGetValue(layerId, out var renderedTiles))
            {
                renderedTiles.Remove(cell);
                if (registration.UsesCorners)
                {
                    RefreshCorners(registration, renderedTiles, cell, previous, null);
                    CompressBounds(registration);
                    UpdateChunkCulling(registration);
                    return true;
                }
            }
            tilemap.SetTile(position, null);
            SetOrderedTiles(registration, position, previous, null);
            CompressBounds(registration);
            UpdateChunkCulling(registration);
            return true;
        }

        private void StartLiveSync(INeoTileGridContent content)
        {
            liveSession = new NeoTileGridRenderSession(this, content);
        }

        private void HandleGridChanged(NeoTileGridChangedArgs args)
        {
            pendingGridChanges.Enqueue(args);
            if (applyingGridChanges)
                return;
            applyingGridChanges = true;
            try
            {
                // Spawn/despawn hooks can synchronously write to the grid.
                // Finish the current hierarchy and its indexes before applying
                // those changes, while still draining before this call returns.
                while (pendingGridChanges.Count != 0)
                {
                    NeoClient? held = HoldLifecycle();
                    try
                    {
                        ApplyGridChange(pendingGridChanges.Dequeue());
                    }
                    finally
                    {
                        held?.ReleaseGetterChanges();
                    }
                }
            }
            finally
            {
                applyingGridChanges = false;
                pendingGridChanges.Clear();
            }
        }

        private void ApplyGridChange(NeoTileGridChangedArgs args)
        {
            if (currentContent == null)
                return;
            if (args.GridValueId != currentContent.Primitive.GridValueId)
                return;

            foreach (var layerChange in args.TileLayers)
            {
                ApplyTileLayerDelta(layerChange);
            }

            if (!renderObjects)
                return;
            foreach (var layerChange in args.ObjectLayers)
            {
                if (!objectLayersByLayerId.TryGetValue(layerChange.LayerId, out var layer))
                {
                    continue;
                }
                ApplyObjectLayerDelta(layer, layerChange);
            }
        }

        private void ApplyTileLayerDelta(NeoTileLayerChangedArgs change)
        {
            if (!tileTargetsByLayerId.TryGetValue(change.LayerId, out var registration) ||
                registration.Target.Tilemap == null)
            {
                return;
            }

            var layer = registration.Layer;
            if (!renderedTilesByLayerId.TryGetValue(layer.LayerId, out var renderedTiles))
            {
                renderedTiles = new Dictionary<Vector2Int, TileBase>();
                renderedTilesByLayerId[layer.LayerId] = renderedTiles;
            }

            if (change.SourceKind != NeoTileGridChangeSourceKind.Direct || smartTileMatcher != null ||
                !TryRenderRangeBatch(registration, renderedTiles, change.CellsToClear, clear: true))
                foreach (var cell in change.CellsToClear)
                {
                    if (change.SourceKind == NeoTileGridChangeSourceKind.Direct)
                    {
                        SetTileBaseAt(registration, renderedTiles, cell, null);
                        continue;
                    }
                    SetResolvedTileAt(registration, renderedTiles, cell);
                }

            if (!TryRenderRangeBatch(registration, renderedTiles, change.CellsToSetOrRefresh))
                foreach (var cell in change.CellsToSetOrRefresh)
                    SetResolvedTileAt(registration, renderedTiles, cell);
            UpdateChunkCulling(registration);

            registration.Provider?.OnRenderTargetChanged(
                new NeoTileLayerRenderTargetChangedContext(
                    this,
                    layer,
                    registration.Content,
                    registration.Target,
                    change));
        }

        // A change to ordinary terrain needs one Tilemap submission. Check the
        // entire batch before writing so smart neighbors, corner maps and
        // overlapping links still follow their normal refresh rules.
        private bool TryRenderRangeBatch(TileLayerTargetRegistration registration,
            Dictionary<Vector2Int, TileBase> rendered, IReadOnlyList<Vector2Int> cells, bool clear = false)
        {
            if (cells.Count < 8 || registration.UsesCorners || registration.HalfOffset || registration.AdditionalMaps != null ||
                registration.Layer is not NeoGeneratedTileLayerValue layer ||
                layer.BoundPrimitive.LookupCache.TileRanges(layer.LayerId) is not { } ranges)
                return false;
            // Unity expects exact lengths. Keep the large weather buffers
            // when a smaller brush intervenes between two field updates.
            if (registration.BatchPositions.Length < cells.Count)
            {
                registration.BatchPositions = new Vector3Int[cells.Count];
                registration.BatchTiles = new TileBase[cells.Count];
            }
            var positions = registration.BatchPositions.Length == cells.Count ? registration.BatchPositions : new Vector3Int[cells.Count];
            var tiles = registration.BatchTiles.Length == cells.Count ? registration.BatchTiles : new TileBase[cells.Count];
            if (clear)
            {
                Array.Clear(tiles, 0, cells.Count);
                for (int i = 0; i < cells.Count; i++)
                {
                    var cell = cells[i];
                    rendered.Remove(cell);
                    positions[i] = new Vector3Int(cell.x, cell.y, 0);
                }
                registration.Target.Tilemap.SetTiles(positions, tiles);
                return true;
            }
            string? last = null;
            TileBase? tile = null;
            for (int i = 0; i < cells.Count; i++)
            {
                var cell = cells[i];
                ranges.WinnerAt(cell, out _, out var type);
                if (type.Length == 0)
                    return false;
                if (last != type)
                {
                    if (!tileBasesByClassId.TryGetValue(type, out tile))
                    {
                        var resolved = layer.RenderProjection(cell);
                        tile = resolved == null ? null : TileBaseFor(resolved.Tile);
                    }
                    if (tile is not Tile && tile is not NeoRuleTile { AdditionalOrders: { Count: 0 } })
                        return false;
                    last = type;
                }
                positions[i] = new Vector3Int(cell.x, cell.y, 0);
                tiles[i] = tile!;
            }
            for (int i = 0; i < cells.Count; i++)
                rendered[cells[i]] = tiles[i];
            SetTileBatch(registration.Target.Tilemap, positions, tiles, cells.Count);
            return true;
        }

        private void SetResolvedTileAt(
            TileLayerTargetRegistration registration,
            Dictionary<Vector2Int, TileBase> renderedTiles,
            Vector2Int cell)
        {
            if (registration.Layer is NeoGeneratedTileLayerValue generated && PlainRangeTile(generated, cell) is { } tile)
            {
                SetTileBaseAt(registration, renderedTiles, cell, tile);
                return;
            }
            var resolved = registration.Layer is NeoGeneratedTileLayerValue layer ? layer.RenderProjection(cell) : NeoWorldLayerRuntimeSupport.GetTile(registration.Layer, cell);
            SetTileBaseAt(registration, renderedTiles, cell, resolved == null ? null : TileBaseFor(resolved.Tile));
        }

        private void SetTileBaseAt(
            TileLayerTargetRegistration registration,
            Dictionary<Vector2Int, TileBase> renderedTiles,
            Vector2Int cell,
            TileBase? nextTile)
        {
            var tilemap = registration.Target.Tilemap;
            var position = new Vector3Int(cell.x, cell.y, 0);
            TileBase? previousTile = renderedTiles.TryGetValue(cell, out var stored)
                ? stored
                : tilemap.GetTile(position);
            if (nextTile == null)
                renderedTiles.Remove(cell);
            else
            {
                EnsureSortingOrders(registration, nextTile, renderedTiles);
                renderedTiles[cell] = nextTile;
            }

            if (registration.UsesCorners)
            {
                RefreshCorners(registration, renderedTiles, cell, previousTile, nextTile);
                return;
            }
            tilemap.SetTile(position, nextTile);
            SetOrderedTiles(registration, position, previousTile, nextTile);
            RefreshIfSmartTileChanged(tilemap, position, previousTile, nextTile);
        }

        private void ApplyObjectLayerDelta(
            IReadOnlyNeoObjectLayerRuntime layer,
            NeoObjectLayerChangedArgs change)
        {
            if (!objectLayerRootsByLayerId.TryGetValue(layer.LayerId, out var root) ||
                root == null)
            {
                root = CreateObjectLayerRoot(EnsureGrid().transform, layer);
                Lifecycle?.OnObjectLayerCreated(new NeoObjectLayerContext(this, layer, root));
            }

            var fallbackSortingOrder = objectLayerFallbackSortingOrdersByLayerId.TryGetValue(
                layer.LayerId,
                out int storedFallbackSortingOrder)
                    ? storedFallbackSortingOrder
                    : objectLayerFallbackSortingOrdersByLayerId.Count * FallbackSortingOrderStride;
            objectLayerFallbackSortingOrdersByLayerId[layer.LayerId] = fallbackSortingOrder;

            foreach (var instanceId in change.RemovedInstances)
            {
                DestroyRenderedObject(instanceId);
            }

            foreach (var instanceId in change.AddedOrChangedInstances)
            {
                var resolved = NeoWorldLayerRuntimeSupport.GetObject(layer, instanceId);
                if (resolved == null || !ShouldRenderObjectInstance(layer, resolved))
                {
                    DestroyRenderedObject(instanceId);
                    continue;
                }
                // Reevaluate lifecycle filters, while retaining controllers and
                // animation on an object that remains visible after it moves
                // or changes without changing its render shape.
                if (objectRootsByInstanceId.TryGetValue(instanceId, out var existing) && existing != null
                    && (change.PositionsOnly || TryUpdateRenderedObject(existing, layer, resolved)))
                {
                    if (placedPositionsByInstanceId.TryGetValue(instanceId, out var placement))
                        placement.Place(resolved.Cell);
                    if (objectVisibilityByInstanceId.TryGetValue(instanceId, out var rendered))
                    {
                        foreach (var behaviour in rendered.Behaviours)
                            behaviour.Cell = resolved.Cell;
                    }
                    continue;
                }
                DestroyRenderedObject(instanceId);
                SpawnObject(root.transform, layer, resolved, fallbackSortingOrder);
            }
        }

        /// <summary>
        /// Updates a changed instance's existing GameObject when its hierarchy
        /// would be rebuilt identically, leaving spawn hooks, added components
        /// and playing animation alone. The watchers installed at spawn already
        /// track positions, sort points, sprites and visibility; this re-reads
        /// all of them once more, and places the root at the cell a respawn
        /// would have used.
        /// </summary>
        /// <returns>False when the GameObject must be rebuilt.</returns>
        private bool TryUpdateRenderedObject(
            GameObject root,
            IReadOnlyNeoObjectLayerRuntime layer,
            NeoObjectProjection instance)
        {
            var instanceId = instance.InstanceId;
            if (!objectShapesByInstanceId.TryGetValue(instanceId, out var shape)
                || !shape.Matches(new RenderedObjectShape(layer, instance.Object, null)))
                return false;
            shape.SortPoint?.Apply();
            if (placedPositionsByInstanceId.TryGetValue(instanceId, out var placed))
                placed.Place(instance.Cell);
            if (objectVisibilityByInstanceId.TryGetValue(instanceId, out var visibility))
            {
                foreach (var bucket in visibility.Buckets)
                    bucket.PositionBinding?.Refresh();
            }
            SyncObjectSprites(instanceId);
            SyncObjectColliders(instanceId);
            SyncObjectVisibility(instanceId);
            return true;
        }

        private void DestroyRenderedObject(NeoObjectInstanceId instanceId)
        {
            NeoClient? held = HoldLifecycle();
            try
            {
                DisposeObjectPositionSubscription(instanceId);
                objectShapesByInstanceId.Remove(instanceId);
                objectSpritesByInstanceId.Remove(instanceId, out var sprites);
                objectCollidersByInstanceId.Remove(instanceId, out var colliders);
                objectVisibilityByInstanceId.Remove(instanceId, out var visibility);
                DespawnLifecycle(visibility, sprites, colliders);
                objectRootsByInstanceId.Remove(instanceId, out var root);
                // Explicit despawn notification while the hierarchy is still
                // intact; NeoObjectBehaviour.OnDestroy is only the fallback for
                // destroy paths that bypass the renderer. TryGetGameObject
                // still answers for these objects until the hooks return.
                NotifyBehavioursDespawned(visibility);
                visibility?.Dispose();
                if (root != null)
                    DestroyCompositionRoot(root);
                UnindexColliders(sprites, colliders);
            }
            finally
            {
                held?.ReleaseGetterChanges();
            }
        }

        /// <summary>
        /// Keeps a rendered object's transform and visibility in sync with its
        /// value model: runtime writes (e.g. a Session-storage Position on the
        /// player spawn, or an Enabled write that equips a hat) move or reveal
        /// the GameObject, and whatever else moves the GameObject writes its
        /// Position back, so the Neo data model stays the single source of
        /// truth for placement.
        /// </summary>
        /// <returns>The handler, which nested values pass their getter changes to.</returns>
        private Action<NeoGeneratedClassValue, NeoMember> TrackObjectPosition(
            GameObject root,
            NeoObjectProjection instance,
            SortPointPair? sortPoint,
            NeoReadOnlyTileGridPrimitive? primitive)
        {
            var instanceId = instance.InstanceId;
            var value = instance.Object;
            var placed = new PlacedObjectPosition(this, root.transform, value, sortPoint, primitive);
            placed.Place(instance.Cell);
            // Coalesce the many leaf writes of a composed animation frame.
            // Flush before ApplyFrame returns, never on a later Unity frame.
            bool positionDirty = false, sortPointDirty = false, visibilityDirty = false, spritesDirty = false,
                allSpritesDirty = false, collidersDirty = false, allCollidersDirty = false;
            void RefreshRendering()
            {
                if (!objectRootsByInstanceId.TryGetValue(instanceId, out var rendered) || rendered == null)
                    return;
                // SetActive and collider changes raise physics exits, which
                // queue until the refresh is done.
                NeoClient? held = HoldLifecycle();
                try
                {
                    if (sortPointDirty)
                        sortPoint!.Apply();
                    if (positionDirty || sortPointDirty)
                        placed.Refresh();
                    if (visibilityDirty)
                        SyncObjectVisibility(instanceId);
                    if (spritesDirty)
                        SyncObjectSprites(instanceId, onlyMarked: !allSpritesDirty);
                    if (collidersDirty)
                        SyncObjectColliders(instanceId, onlyMarked: !allCollidersDirty);
                    positionDirty = sortPointDirty = visibilityDirty = spritesDirty = allSpritesDirty = false;
                    collidersDirty = allCollidersDirty = false;
                }
                finally
                {
                    held?.ReleaseGetterChanges();
                }
            }
            Action refresh = RefreshRendering;
            void Changed(NeoGeneratedClassValue changedValue, NeoMember changedMember)
            {
                string? leafKey = PlacementLeafKey(changedValue, changedMember);
                positionDirty |= leafKey is null or "Position" or "Rotation";
                // A Position write never reads the sort point; a container
                // write may have bubbled from the group.
                sortPointDirty |= sortPoint is not null
                    && (changedMember is NeoMemberClass or NeoMemberList or NeoMemberDictionary
                        || sortPoint.IsGroupChange(changedMember));
                visibilityDirty |= ChangeCanCarryEnabled(leafKey);
                bool sprites = ChangeCanCarrySpriteState(leafKey);
                bool colliders = ChangeCanCarryCollider(leafKey);
                // A generated sprite raises its own changes, so an edit a list
                // re-raised from one of its entries marks nothing more.
                if ((sprites || colliders)
                    && changedMember is not NeoMemberList { ActiveListChange: { IsDescendantEdit: true } }
                    && (changedMember is NeoMemberList or NeoMemberDictionary
                        || !MarkRendered(instanceId, changedValue)))
                {
                    allSpritesDirty |= sprites;
                    allCollidersDirty |= colliders;
                }
                spritesDirty |= sprites;
                collidersDirty |= colliders;
                if (positionDirty || sortPointDirty || visibilityDirty || spritesDirty || collidersDirty)
                    value.Client.RefreshAnimationRendering(refresh);
            }
            DisposeObjectPositionSubscription(instanceId);
            placed.Subscription = value.WatchAnyChange(
                (changedValue, changedMember, _) => Changed(changedValue, changedMember));
            placed.TrackAncestors(Changed);
            placedPositionsByInstanceId[instanceId] = placed;
            return Changed;
        }

        /// <summary>
        /// A placed object's transform and the Position it renders. The
        /// object sits at its Position plus its sort point, measured from the
        /// layer-space origin that Position is relative to. The renderer moves
        /// it when Position or the sort point changes; anything else that
        /// moves it, such as a Rigidbody2D, a NavMeshAgent or game code,
        /// writes Position back in <see cref="LateUpdate"/>. A written Position
        /// counts as applied, so its own change does not move the object again.
        /// A move the grid rejects puts the object back. Rotation only goes
        /// one way: the renderer turns the object when Rotation changes, and
        /// leaves a turn from physics or game code alone.
        /// </summary>
        private sealed class PlacedObjectPosition : IDisposable
        {
            private readonly NeoTileGridRenderer renderer;
            private readonly Transform transform;
            private readonly NeoGeneratedClassValue value;
            private readonly INeoWorldObjectValue? worldObject;
            private readonly SortPointPair? sortPoint;
            private readonly bool writable;
            private Vector3 origin;
            private Quaternion originRotation = Quaternion.identity;
            private Quaternion appliedRotation = Quaternion.identity;
            private Vector3 applied;
            private Vector3 appliedPosition;
            private Vector3 appliedPoint;
            private readonly Transform layerParent;
            private int positionedAncestorCount;
            private readonly List<NeoGeneratedClassValue> ancestors = new();
            private readonly List<IDisposable> ancestorSubscriptions = new();

            public PlacedObjectPosition(
                NeoTileGridRenderer renderer,
                Transform transform,
                NeoGeneratedClassValue value,
                SortPointPair? sortPoint,
                NeoReadOnlyTileGridPrimitive? primitive)
            {
                this.renderer = renderer;
                this.transform = transform;
                layerParent = transform.parent;
                this.value = value;
                worldObject = value as INeoWorldObjectValue;
                this.sortPoint = sortPoint;
                writable = worldObject is not null && !value.IsReadOnly;
                var graph = primitive?.LookupCache.Primitive.PlacementGraph;
                if (primitive is not null && value.valueId is string id && graph?.Nodes.TryGetValue(id, out var node) == true)
                    for (var ancestor = node.Parent; ancestor is not null; ancestor = ancestor.Parent)
                        if (primitive.ResolveGeneratedClassValue(ancestor.Row.id) is { } generated)
                            ancestors.Add(generated);
                positionedAncestorCount = ancestors.Count;
            }

            public void TrackAncestors(Action<NeoGeneratedClassValue, NeoMember> changed)
            {
                foreach (var ancestor in ancestors)
                {
                    ancestorSubscriptions.Add(ancestor.WatchAnyChange((value, member, _) => changed(value, member)));
                    if (ancestor is INeoSortingGroupSource && ancestor.valueId is string id)
                    {
                        if (!renderer.sortingGroupDescendantsByValueId.TryGetValue(id, out var descendants))
                            renderer.sortingGroupDescendantsByValueId[id] = descendants = new();
                        descendants.Add(this);
                    }
                }
                Reparent();
            }

            public void Reparent()
            {
                if (transform == null)
                    return;
                var parent = layerParent;
                int count = ancestors.Count;
                for (int index = 0; index < ancestors.Count; index++)
                {
                    var ancestor = ancestors[index];
                    if (ancestor.valueId is string id
                        && renderer.sortingGroupContentsByValueId.TryGetValue(id, out var content)
                        && content != null)
                    {
                        parent = content;
                        count = index;
                        break;
                    }
                }
                if (transform.parent == parent && positionedAncestorCount == count)
                    return;
                positionedAncestorCount = count;
                transform.SetParent(parent, false);
                (origin, originRotation) = AncestorFrame();
                Apply(worldObject?.Position.Value ?? appliedPosition);
            }

            public bool AncestorsEnabled
            {
                get
                {
                    foreach (var ancestor in ancestors)
                        if (ancestor is INeoWorldObjectValue world && !world.Enabled)
                            return false;
                    return true;
                }
            }

            /// <summary>The frame Position is measured in, composed from the outermost ancestor in.</summary>
            private (Vector3 Origin, Quaternion Rotation) AncestorFrame()
            {
                var offset = Vector3.zero;
                var rotation = Quaternion.identity;
                // The anchor group's Content already carries its own and all
                // higher placements. Counting them again would move children twice.
                for (int index = positionedAncestorCount - 1; index >= 0; index--)
                {
                    if (ancestors[index] is not INeoWorldObjectValue world)
                        continue;
                    offset += rotation * world.Position.Value;
                    rotation *= RotationOf(world);
                }
                return (renderer.CellOffsetToLocalPosition(offset), rotation);
            }

            public IDisposable? Subscription
            {
                get; set;
            }

            /// <summary>
            /// Places the object in <paramref name="cell"/>, the cell its
            /// rounded Position occupies, keeping Position's fractional part.
            /// </summary>
            public void Place(Vector2Int cell)
            {
                var position = worldObject?.Position.Value ?? Vector3.zero;
                if (ancestors.Count == 0)
                    origin = renderer.CellOffsetToLocalPosition(cell - new Vector2Int(
                        Mathf.RoundToInt(position.x),
                        Mathf.RoundToInt(position.y)));
                else
                    (origin, originRotation) = AncestorFrame();
                Apply(position);
            }

            /// <summary>Moves the object when its Position, Rotation or sort point changed.</summary>
            public void Refresh()
            {
                if (worldObject is null)
                    return;
                var position = worldObject.Position.Value;
                var (nextOrigin, nextRotation) = ancestors.Count == 0 ? (origin, originRotation) : AncestorFrame();
                if (position == appliedPosition && Point == appliedPoint && nextOrigin == origin
                    && (nextRotation * RotationOf(worldObject)).Equals(appliedRotation))
                    return;
                (origin, originRotation) = (nextOrigin, nextRotation);
                Apply(position);
            }

            /// <summary>
            /// Whether something other than the renderer moved the object since
            /// the renderer last placed it or wrote it back.
            /// </summary>
            public bool Moved =>
                writable
                && transform != null
                && transform.localPosition != applied;

            /// <summary>Writes the object's moved transform back to Position.</summary>
            public void WriteBack()
            {
                if (!Moved)
                    return;
                var position = appliedPosition;
                applied = transform.localPosition;
                appliedPoint = Point;
                appliedPosition = Quaternion.Inverse(originRotation)
                    * (applied - origin - appliedRotation * appliedPoint) / renderer.cellSize;
                try
                {
                    NeoGeneratedTypesSupport.SetPlacementVector3(
                        value.WritableBackingNode,
                        "Position",
                        new NeoReadOnlyVector3(appliedPosition));
                }
                catch (NeoPlacementValidationException)
                {
                    Apply(position);
                }
            }

            public void Dispose()
            {
                Subscription?.Dispose();
                foreach (var subscription in ancestorSubscriptions)
                    subscription.Dispose();
                foreach (var ancestor in ancestors)
                {
                    if (ancestor.valueId is string id
                        && renderer.sortingGroupDescendantsByValueId.TryGetValue(id, out var descendants))
                    {
                        descendants.Remove(this);
                        if (descendants.Count == 0)
                            renderer.sortingGroupDescendantsByValueId.Remove(id);
                    }
                }
            }

            private Vector3 Point => sortPoint?.Point ?? Vector3.zero;

            private void Apply(Vector3 position)
            {
                appliedPosition = position;
                appliedPoint = Point;
                var rotation = worldObject is null ? originRotation : originRotation * RotationOf(worldObject);
                applied = origin + originRotation * renderer.CellOffsetToLocalPosition(position)
                    + rotation * appliedPoint;
                bool turned = !rotation.Equals(appliedRotation);
                appliedRotation = rotation;
                if (transform == null)
                    return;
                transform.localPosition = applied;
                if (turned)
                    transform.localRotation = rotation;
            }
        }

        // Physics, NavMeshAgents and game updates have moved their objects by now.
        private void LateUpdate()
        {
            foreach (var placed in placedPositionsByInstanceId.Values)
            {
                if (placed.Moved)
                    movedPlacements.Add(placed);
            }
            // A Position write can re-render its object, so none is written
            // while the placements are enumerated.
            foreach (var placed in movedPlacements)
                placed.WriteBack();
            movedPlacements.Clear();
            // P98: LateUpdate hooks read the Positions just written back.
            RunLifecyclePhase(NeoLifecyclePhases.LateUpdate, Time.deltaTime);
        }

        /// <summary>
        /// The <see cref="ChangeCanCarryEnabled"/> gate, asked about the three
        /// members a <see cref="SpriteRenderer"/> mirrors from a sprite object.
        /// Same shape and same reason: a container write may have bubbled from
        /// any descendant and has to be honoured, while a scalar leaf the
        /// placement owns directly under some other key — the common per-frame
        /// Position override — is safely skipped.
        /// </summary>
        private static bool ChangeCanCarrySpriteState(string? leafKey) =>
            leafKey is null or SpriteMemberKey or FlipXMemberKey or FlipYMemberKey
                or MaskInteractionMemberKey or "SortingOrder" or "Size";

        /// <summary>
        /// Marks the sprites and colliders <paramref name="value"/> governs for
        /// the next sync.
        /// </summary>
        /// <returns>False when the value is not one the instance rendered, such as an ancestor.</returns>
        private bool MarkRendered(NeoObjectInstanceId instanceId, NeoGeneratedClassValue value)
        {
            if (!objectVisibilityByInstanceId.TryGetValue(instanceId, out var visibility))
                return false;
            bool rendered = false;
            foreach (var bucket in visibility.Buckets)
                rendered |= ReferenceEquals(bucket.Value, value);
            if (!rendered)
                return false;
            if (objectSpritesByInstanceId.TryGetValue(instanceId, out var sprites))
            {
                foreach (var binding in sprites)
                {
                    if (ReferenceEquals(binding.Value, value))
                        binding.Marked = true;
                }
            }
            if (objectCollidersByInstanceId.TryGetValue(instanceId, out var colliders))
            {
                foreach (var collider in colliders)
                {
                    if (ReferenceEquals(collider.Source, value))
                        collider.Marked = true;
                }
            }
            return true;
        }

        /// <summary>
        /// Re-reads every rendered sprite child's <c>Size</c>, <c>Sprite</c>, flips, and mask
        /// interaction from the value that governs it. The value model is the
        /// single source of truth for what is drawn, the same way it already is
        /// for position and visibility.
        /// Sorting uses the retained layer order plus the current authored
        /// offset, so repeated writes never accumulate the previous offset.
        /// </summary>
        /// <param name="onlyMarked">
        /// Skips a generated sprite that no change to its value marked. A
        /// generated value raises its own changes; any other value re-reads.
        /// </param>
        private void SyncObjectSprites(NeoObjectInstanceId instanceId, bool onlyMarked = false)
        {
            if (!objectSpritesByInstanceId.TryGetValue(instanceId, out var sprites))
            {
                return;
            }
            foreach (var binding in sprites)
            {
                if (onlyMarked && !binding.Marked && binding.Value is NeoGeneratedClassValue)
                    continue;
                binding.Marked = false;
                var renderer = binding.Renderer;
                if (renderer == null)
                    continue;
                var sprite = binding.Value.Sprite;
                // Unity's destroyed assets compare equal to null.
                if (sprite == null)
                    sprite = null;
                var cellSpan = CellSpanFromSize(binding.Value.Size);
                bool sizeChanged = binding.CellSpan != cellSpan;
                if (sizeChanged)
                    binding.CellSpan = cellSpan;
                bool geometryChanged = sizeChanged || !ReferenceEquals(renderer.sprite, sprite)
                    || renderer.flipX != binding.Value.FlipX
                    || renderer.flipY != binding.Value.FlipY
                    || (sprite == null && binding.BoundsCollider != null && binding.BoundsCollider.enabled);
                // Assigning an unchanged sprite is a native round-trip per
                // renderer per frame; a rig with six layers plays at 8 FPS.
                if (!ReferenceEquals(renderer.sprite, sprite))
                {
                    renderer.sprite = sprite;
                }
                ApplySpriteState(renderer, binding.Value);
                int sortingOrder = binding.BaseSortingOrder + (binding.Value.SortingOrder ?? 0);
                if (renderer.sortingOrder != sortingOrder)
                    renderer.sortingOrder = sortingOrder;
                if (geometryChanged)
                {
                    var centerOffset = SpritePlacementOffset(binding.Value, cellSize);
                    renderer.transform.localPosition = binding.FollowsPosition
                        ? CellOffsetToLocalPosition(binding.Value.Position) + RotationOf(binding.Value) * centerOffset
                        : centerOffset;
                    ApplySpriteGeometry(renderer, binding.CellSpan, binding.BoundsCollider);
                }
            }
        }

        /// <summary>
        /// The <see cref="ChangeCanCarryEnabled"/> gate, asked about
        /// <c>Collider</c>: a container write may have bubbled from any
        /// descendant's collider.
        /// </summary>
        private static bool ChangeCanCarryCollider(string? leafKey) =>
            leafKey is null or "Size" or "Sprite" or "FlipX" or "FlipY"
                || string.Equals(leafKey, ColliderMemberKey, StringComparison.Ordinal);

        /// <summary>Re-reads every collider an instance rendered from the value that governs it.</summary>
        /// <param name="onlyMarked">
        /// Skips a generated sprite's collider that no change to the sprite
        /// marked. A generated sprite raises its own changes; any other
        /// collider re-reads.
        /// </param>
        private void SyncObjectColliders(NeoObjectInstanceId instanceId, bool onlyMarked = false)
        {
            if (!objectCollidersByInstanceId.TryGetValue(instanceId, out var colliders))
                return;
            // A value that first carries a collider now gets its component, which `other` must resolve.
            NeoClient? physics = tileCacheClient is { PhysicsHooksActive: true } client ? client : null;
            foreach (var collider in colliders)
            {
                if (onlyMarked && !collider.Marked && collider.Source is INeoSpriteObjectValue and NeoGeneratedClassValue)
                    continue;
                collider.Marked = false;
                collider.Sync(cellSize);
                if (physics is not null)
                    IndexCollider(physics, collider);
            }
        }

        /// <summary>
        /// Whether a member write could have touched an <c>Enabled</c> value
        /// anywhere in the placement's subtree, and is therefore worth
        /// reconciling visibility for. This gate is the difference between a
        /// clip frame costing one transform write and costing a walk of every
        /// value the placement rendered.
        /// <para>
        /// A descendant's write reaches this subscription as the container it
        /// bubbled through — a list node re-raises the change as itself — so a
        /// nested <c>Enabled</c> arrives as the placement's composition list,
        /// never as the nested bool. Any container therefore has to be
        /// honoured. What is safely skipped is the hot case: a scalar leaf the
        /// placement owns directly under a key other than <c>Enabled</c>, which
        /// is every per-frame override an animation clip writes on the
        /// placement itself.
        /// </para>
        /// </summary>
        /// <param name="leafKey">The write's <see cref="PlacementLeafKey"/>.</param>
        private static bool ChangeCanCarryEnabled(string? leafKey) =>
            leafKey is null || string.Equals(leafKey, EnabledMemberKey, StringComparison.Ordinal);

        /// <summary>
        /// The placement's own schema key of the scalar leaf a member write
        /// landed on, which the gates above test; null for a write that could
        /// carry anything. Found once per write rather than once per gate,
        /// since finding it walks the placement's children.
        /// </summary>
        private static string? PlacementLeafKey(
            NeoGeneratedClassValue changedValue,
            NeoMember changedMember)
        {
            if (changedMember is NeoMemberClass or NeoMemberList or NeoMemberDictionary)
                return null;
            // A leaf that bubbled up through a Class chain rather than one of
            // the placement's own schema keys. Its key is unknowable from
            // here, so it is honoured rather than risk a stale hide.
            return changedValue.BackingNode.TryGetSchemaKeyForChild(changedMember, out string? schemaKey)
                ? schemaKey
                : null;
        }

        /// <summary>
        /// Reapplies every rendered GameObject's active state from the value
        /// that governs it. Deactivating a composition root already hides its
        /// descendants, so a child whose own Enabled is true stays true and is
        /// restored the moment its parent comes back.
        /// <para>
        /// The value model is the single source of truth for visibility, the
        /// same way it already is for Position: calling
        /// <see cref="GameObject.SetActive"/> directly on a renderer-spawned
        /// object is reverted the next time that object's own <c>Enabled</c>
        /// changes. Write <c>Enabled</c> instead.
        /// </para>
        /// </summary>
        private void SyncObjectVisibility(NeoObjectInstanceId instanceId)
        {
            if (!objectVisibilityByInstanceId.TryGetValue(instanceId, out var visibility))
            {
                return;
            }

            bool flipped = false;
            foreach (var bucket in visibility.Buckets)
            {
                var enabled = bucket.Value.Enabled;
                if (ReferenceEquals(bucket, visibility.Buckets[0]) && placedPositionsByInstanceId.TryGetValue(instanceId, out var placed))
                    enabled &= placed.AncestorsEnabled;
                // One managed bool read per value settles the common case. Only
                // a value that actually flipped reaches a native GameObject.
                if (bucket.Applied == enabled)
                    continue;
                bucket.Applied = enabled;
                var gameObject = bucket.GameObject;
                if (gameObject == null || gameObject.activeSelf == enabled)
                    continue;
                gameObject.SetActive(enabled);
                flipped = true;
            }
            // A flip changes its descendants' activity too.
            if (flipped)
                QueueLifecycleTransitions(visibility);
        }

        private void RegisterSortingGroup(string valueId, Transform content)
        {
            sortingGroupContentsByValueId[valueId] = content;
            if (sortingGroupDescendantsByValueId.TryGetValue(valueId, out var descendants))
                foreach (var descendant in descendants)
                    descendant.Reparent();
        }

        private void UnregisterSortingGroup(string valueId, GameObject owner)
        {
            if (!sortingGroupContentsByValueId.TryGetValue(valueId, out var content)
                || content == null || content.parent != owner.transform)
                return;
            sortingGroupContentsByValueId.Remove(valueId);
            if (sortingGroupDescendantsByValueId.TryGetValue(valueId, out var descendants))
                foreach (var descendant in descendants)
                    descendant.Reparent();
        }

        private void DisposeObjectPositionSubscription(NeoObjectInstanceId instanceId)
        {
            if (placedPositionsByInstanceId.Remove(instanceId, out var placed))
                placed.Dispose();
        }

        private void DisposeObjectPositionSubscriptions()
        {
            foreach (var placed in placedPositionsByInstanceId.Values)
                placed.Dispose();
            placedPositionsByInstanceId.Clear();
        }

        private Grid EnsureGrid()
        {
            if (unityGrid == null)
            {
                unityGrid = GetComponent<Grid>();
                if (unityGrid == null)
                {
                    unityGrid = gameObject.AddComponent<Grid>();
                }
            }

            // Every write rebuilds the tilemap colliders. Vector3's == ignores small changes.
            var size = new Vector3(cellSize, cellSize, 0f);
            if (!unityGrid.cellSize.Equals(size))
                unityGrid.cellSize = size;
            return unityGrid;
        }

        /// <summary>
        /// Despawns every rendered object and clears what drew them, held
        /// throughout, so lifecycle hooks drain once the teardown is done.
        /// </summary>
        /// <param name="grid">The grid whose children go, or null when the renderer is being destroyed with them.</param>
        /// <param name="forgetContent">Forget the content after the despawn hooks, before the targets go.</param>
        private void TearDownRendered(Transform? grid, NeoTileLayerRenderTargetDestroyReason reason, bool forgetContent = false)
        {
            NeoClient? held = HoldLifecycle();
            try
            {
                NotifyRenderedObjectsDespawned(held is not null);
                if (forgetContent)
                {
                    currentContent = null;
                    renderedPrimitive = null;
                }
                DestroyAllTileTargets(reason);
                if (grid != null)
                    ClearChildren(grid);
                ClearRenderedIndexes();
            }
            finally
            {
                held?.ReleaseGetterChanges();
            }
        }

        // Play-mode destruction is deferred, so teardown runs despawn hooks
        // first, while TryGetGameObject still answers for objects and links,
        // as DestroyRenderedObject does.
        private void NotifyRenderedObjectsDespawned(bool hooked)
        {
            if (hooked)
                foreach (var pair in objectVisibilityByInstanceId)
                    DespawnLifecycle(
                        pair.Value,
                        objectSpritesByInstanceId.GetValueOrDefault(pair.Key),
                        objectCollidersByInstanceId.GetValueOrDefault(pair.Key));
            foreach (var visibility in objectVisibilityByInstanceId.Values)
                NotifyBehavioursDespawned(visibility);
        }

        // Children first, the reverse of spawn.
        private static void NotifyBehavioursDespawned(ObjectVisibilityIndex? visibility)
        {
            if (visibility is null)
                return;
            var behaviours = visibility.Behaviours;
            for (int i = behaviours.Count - 1; i >= 0; i--)
            {
                if (behaviours[i] != null)
                    behaviours[i].NotifyDespawned();
            }
        }

        private void ClearRenderedIndexes()
        {
            tileTargetsByLayerId.Clear();
            renderedTilesByLayerId.Clear();
            objectLayersByLayerId.Clear();
            objectLayerRootsByLayerId.Clear();
            DisposeObjectPositionSubscriptions();
            objectRootsByInstanceId.Clear();
            sortingGroupContentsByValueId.Clear();
            sortingGroupDescendantsByValueId.Clear();
            foreach (var visibility in objectVisibilityByInstanceId.Values)
                visibility.Dispose();
            objectVisibilityByInstanceId.Clear();
            foreach (var pair in objectCollidersByInstanceId)
                UnindexColliders(objectSpritesByInstanceId.GetValueOrDefault(pair.Key), pair.Value);
            objectSpritesByInstanceId.Clear();
            objectCollidersByInstanceId.Clear();
            objectShapesByInstanceId.Clear();
            objectLayerFallbackSortingOrdersByLayerId.Clear();
        }

        private TileLayerTargetRegistration CreateTileLayerTarget(
            Transform parent,
            IReadOnlyNeoTileLayerRuntime layer,
            INeoTileGridContent? content,
            int fallbackSortingOrder)
        {
            if (tileTargetsByLayerId.TryGetValue(layer.LayerId, out var previous))
            {
                DestroyTileTarget(
                    previous,
                    NeoTileLayerRenderTargetDestroyReason.Replaced);
            }

            int effectiveSortingOrder = layer.SortingOrder ?? fallbackSortingOrder;
            var provider = layer as INeoTileLayerRenderTargetProvider;
            var createContext = new NeoTileLayerCreateContext(
                this,
                layer,
                content,
                parent,
                effectiveSortingOrder);
            NeoTileLayerRenderTarget? target = null;
            try
            {
                target = provider?.CreateRenderTarget(createContext);
                target ??= CreateDefaultTileLayerTarget(parent, layer);
                ValidateTileLayerTarget(layer, parent, target);

                // Preserve the prefab anchor and the grid's logical cell coordinates.
                var offset = layer is NeoGeneratedTileLayerValue authored ? authored.RenderTileOffset : Vector2.zero;
                target.Tilemap.tileAnchor += (Vector3)offset;

                var renderer = target.Tilemap.GetComponent<TilemapRenderer>();
                ApplySorting(renderer, layer.SortingLayerName, effectiveSortingOrder);

                var registration = new TileLayerTargetRegistration(
                    this,
                    layer,
                    content,
                    target,
                    provider);
                var lifetime = target.Root.AddComponent<NeoTileLayerRenderTargetLifetime>();
                lifetime.Initialize(() => OnTileLayerTargetDestroyed(registration));

                registration.HalfOffset = offset.Equals(new Vector2(0.5f, 0.5f));
                if (offset != Vector2.zero)
                    registration.CullingFloor = PadChunkCulling(target.Tilemap, renderer, offset);
                tileTargetsByLayerId[layer.LayerId] = registration;
                tileTargetsByRoot[target.Root] = registration;
                tileTargetsByTilemap[target.Tilemap] = registration;
                return registration;
            }
            catch
            {
                if (target != null && target.Root != null &&
                    !tileTargetsByRoot.ContainsKey(target.Root))
                {
                    DestroyTargetRoot(target.Root);
                }
                throw;
            }
        }

        private static NeoTileLayerRenderTarget CreateDefaultTileLayerTarget(
            Transform parent,
            IReadOnlyNeoTileLayerRuntime layer)
        {
            var root = new GameObject($"Tile Layer - {layer.DisplayName}");
            root.transform.SetParent(parent, false);
            var tilemap = root.AddComponent<Tilemap>();
            root.AddComponent<TilemapRenderer>();
            return new NeoTileLayerRenderTarget(root, tilemap);
        }

        private void ValidateTileLayerTarget(
            IReadOnlyNeoTileLayerRuntime layer,
            Transform parent,
            NeoTileLayerRenderTarget target)
        {
            string description =
                $"tile layer '{NeoDiagnostic.NameOf(layer)}' (id '{layer.LayerId}')";
            if (target.Root == null)
            {
                throw new InvalidOperationException(
                    $"Render target for {description} has a destroyed root GameObject.");
            }
            if (target.Tilemap == null)
            {
                throw new InvalidOperationException(
                    $"Render target for {description} has a destroyed Tilemap.");
            }
            if (target.Root.transform.parent != parent)
            {
                throw new InvalidOperationException(
                    $"Render target root for {description} must be parented directly beneath " +
                    $"the renderer Grid '{parent.name}'.");
            }
            if (target.Tilemap.transform != target.Root.transform &&
                !target.Tilemap.transform.IsChildOf(target.Root.transform))
            {
                throw new InvalidOperationException(
                    $"Render target Tilemap for {description} must be on the target root or one " +
                    "of its descendants.");
            }
            if (!target.Tilemap.TryGetComponent<TilemapRenderer>(out _))
            {
                throw new InvalidOperationException(
                    $"Render target Tilemap for {description} must have a TilemapRenderer on " +
                    "the same GameObject.");
            }

            if (tileTargetsByTilemap.TryGetValue(target.Tilemap, out var tilemapOwner))
            {
                throw new InvalidOperationException(
                    $"Render target Tilemap for {description} is already registered to tile layer " +
                    $"'{NeoDiagnostic.NameOf(tilemapOwner.Layer)}' (id '{tilemapOwner.Layer.LayerId}').");
            }

            if (tileTargetsByRoot.TryGetValue(target.Root, out var rootOwner))
            {
                throw new InvalidOperationException(
                    $"Render target root for {description} is already registered to tile layer " +
                    $"'{NeoDiagnostic.NameOf(rootOwner.Layer)}' (id '{rootOwner.Layer.LayerId}').");
            }
        }

        private static NeoTileLayerRenderTargetContext CreateTargetContext(
            TileLayerTargetRegistration registration) =>
            new(
                registration.Renderer,
                registration.Layer,
                registration.Content,
                registration.Target);

        private void DestroyAllTileTargets(NeoTileLayerRenderTargetDestroyReason reason)
        {
            DestroyTileTargets(
                new List<TileLayerTargetRegistration>(tileTargetsByLayerId.Values),
                reason);
        }

        private void DestroyTileTargets(
            IEnumerable<TileLayerTargetRegistration> registrations,
            NeoTileLayerRenderTargetDestroyReason reason)
        {
            foreach (var registration in registrations)
            {
                DestroyTileTarget(registration, reason);
            }
        }

        private void DestroyTileTarget(
            TileLayerTargetRegistration registration,
            NeoTileLayerRenderTargetDestroyReason reason)
        {
            NotifyTileLayerTargetDestroying(registration, reason);
            RemoveActiveTileTargetIndexes(registration);
            if (registration.Target.Root != null)
            {
                DestroyTargetRoot(registration.Target.Root);
            }
        }

        private void NotifyTileLayerTargetDestroying(
            TileLayerTargetRegistration registration,
            NeoTileLayerRenderTargetDestroyReason reason)
        {
            if (registration.DidNotifyDestroying)
                return;
            registration.DidNotifyDestroying = true;
            registration.DestroyReason = reason;
            try
            {
                registration.Provider?.OnRenderTargetDestroying(
                    new NeoTileLayerRenderTargetDestroyContext(
                        this,
                        registration.Layer,
                        registration.Content,
                        registration.Target,
                        reason));
            }
            catch (Exception exception)
            {
                Debug.LogException(exception, this);
            }
        }

        private void OnTileLayerTargetDestroyed(TileLayerTargetRegistration registration)
        {
            if (registration.DidNotifyDestroyed)
                return;
            if (!registration.DidNotifyDestroying)
            {
                NotifyTileLayerTargetDestroying(
                    registration,
                    NeoTileLayerRenderTargetDestroyReason.ExternallyDestroyed);
            }

            registration.DidNotifyDestroyed = true;
            RemoveActiveTileTargetIndexes(registration);
            tileTargetsByRoot.Remove(registration.Target.Root);
            tileTargetsByTilemap.Remove(registration.Target.Tilemap);
            try
            {
                registration.Provider?.OnRenderTargetDestroyed(
                    new NeoTileLayerRenderTargetDestroyedContext(
                        this,
                        registration.Layer,
                        registration.Content,
                        registration.Target,
                        registration.DestroyReason));
            }
            catch (Exception exception)
            {
                Debug.LogException(exception, this);
            }
        }

        private void RemoveActiveTileTargetIndexes(
            TileLayerTargetRegistration registration)
        {
            if (tileTargetsByLayerId.TryGetValue(registration.Layer.LayerId, out var current) &&
                ReferenceEquals(current, registration))
            {
                tileTargetsByLayerId.Remove(registration.Layer.LayerId);
            }
        }

        private static void DestroyTargetRoot(GameObject root)
        {
            if (root == null)
                return;
            if (Application.isPlaying)
            {
                UnityEngine.Object.Destroy(root);
            }
            else
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        private GameObject CreateObjectLayerRoot(
            Transform parent,
            IReadOnlyNeoObjectLayerRuntime layer)
        {
            var go = new GameObject($"Object Layer - {layer.DisplayName}");
            go.transform.SetParent(parent, false);
            objectLayerRootsByLayerId[layer.LayerId] = go;
            return go;
        }

        private void SpawnObject(
            Transform parent,
            IReadOnlyNeoObjectLayerRuntime layer,
            NeoObjectProjection instance,
            int layerFallbackSortingOrder)
        {
            NeoClient? held = HoldLifecycle();
            try
            {
                var go = BuildObjectRoot(parent, layer, instance, layerFallbackSortingOrder);
                objectRootsByInstanceId[instance.InstanceId] = go;
                // Attached last so every spawn hook observes a fully-built
                // hierarchy (composition children, authored colliders, sprite
                // art) — e.g. an added Rigidbody2D composes with the BoxCollider2D.
                AttachObjectBehaviours(go, layer, instance);
                // Spawn hooks can assign a sprite or collider. Reconcile those
                // writes before queued grid changes and lifecycle effects run.
                SyncObjectSprites(instance.InstanceId);
                SyncObjectColliders(instance.InstanceId);
                // Applied only after Initialize, so the spawn hook sees an active,
                // fully-built *subtree* as its contract promises — a disabled
                // composition child is built and left active through composition
                // and deactivated here, alongside the placed root, so a hook's
                // GetComponentsInChildren does not silently miss hidden layers.
                // The root's own collider follows GameObject activity for free.
                SyncObjectVisibility(instance.InstanceId);
                QueueSpawnedLifecycle(instance.InstanceId);
            }
            finally
            {
                held?.ReleaseGetterChanges();
            }
        }

        /// <summary>
        /// Gives the placed root and every <c>NeoObject</c> GameObject under it
        /// a behaviour, initialized parents first in build order (P111 §5).
        /// </summary>
        private void AttachObjectBehaviours(
            GameObject root,
            IReadOnlyNeoObjectLayerRuntime layer,
            NeoObjectProjection instance)
        {
            var visibility = objectVisibilityByInstanceId[instance.InstanceId];
            var behaviours = visibility.Behaviours;
            var rootBehaviour = root.AddComponent<NeoObjectBehaviour>();
            behaviours.Add(rootBehaviour);
            rootBehaviour.Initialize(this, layer, instance, instance.Object, isRoot: true);
            foreach (var bucket in visibility.Buckets)
            {
                // The generated NeoObject is the class that carries spawn hooks.
                if (ReferenceEquals(bucket.GameObject, root)
                    || bucket.Value is not (NeoGeneratedClassValue value and INeoObjectSpawnHooks))
                    continue;
                var behaviour = bucket.GameObject.AddComponent<NeoObjectBehaviour>();
                behaviours.Add(behaviour);
                behaviour.Initialize(this, layer, instance, value, isRoot: false);
            }
        }

        private GameObject BuildObjectRoot(
            Transform parent,
            IReadOnlyNeoObjectLayerRuntime layer,
            NeoObjectProjection instance,
            int layerFallbackSortingOrder)
        {
            var go = new GameObject($"Object - {instance.InstanceId.Value}");
            go.transform.SetParent(parent, false);
            // Membership rank and child index add nothing: only authored orders
            // separate objects, so the camera's transparency sort axis decides.
            var sortingOrder = layer.SortingOrder ?? layerFallbackSortingOrder;
            // Attached before children render so every descendant renderer is
            // parented under a group that already exists.
            var sortPoint = AttachSortingGroup(go, layer, instance.Object, sortingOrder);
            var content = sortPoint?.Content ?? go.transform;
            var changed = TrackObjectPosition(go, instance, sortPoint, (layer as NeoGeneratedObjectLayerValue)?.BoundPrimitive);

            var visibility = new ObjectVisibilityIndex(this, changed);
            objectVisibilityByInstanceId[instance.InstanceId] = visibility;
            var sprites = new List<RenderedObjectSprite>();
            objectSpritesByInstanceId[instance.InstanceId] = sprites;
            var colliders = new List<RenderedObjectCollider>();
            objectCollidersByInstanceId[instance.InstanceId] = colliders;
            // Registered without applying: the whole subtree — placed root and
            // every composition child — stays active until the spawn hook has
            // observed it, so SpawnObject applies the index once Initialize has
            // run.
            if (instance.Object is INeoWorldObjectValue rootObject)
            {
                visibility.Register(rootObject, go, trackPosition: false, sortPoint: sortPoint);
            }

            // A placed sprite draws its own art under its children (P111 §4).
            if (instance.Object is INeoSpriteObjectValue spriteObject)
                RenderSpriteChild(content, layer, spriteObject, Vector3.zero, Quaternion.identity, sortingOrder, sprites, colliders: null);
            RenderObjectComposition(
                content,
                layer,
                instance.Object,
                sortingOrder,
                new HashSet<string>(),
                0,
                visibility,
                sprites,
                colliders);

            // Authored collider values are grid cells, measured from the
            // placement cell's corner, the same contract the web editor renders.
            if (instance.Object is INeoColliderSource colliderSource)
                AddColliderBinding(colliders, go, colliderSource, Vector2.zero, sortPoint);

            objectShapesByInstanceId[instance.InstanceId] =
                new RenderedObjectShape(layer, instance.Object, sortPoint);
            return go;
        }

        /// <summary>
        /// Adds a Unity SortingGroup to the object when the value authored one,
        /// so the object and its children sort as a single unit. Sorting layer
        /// and order come from the object layer group, exactly as they do for
        /// a SpriteRenderer, so the group ties with the layer's other objects
        /// and sorts along the transparency axis at the authored sort point:
        /// the object sits at that point, with its rendered children under the
        /// returned pair's <see cref="SortPointPair.Content"/>.
        /// </summary>
        /// <returns>Null, adding nothing, when the value is ungrouped.</returns>
        private SortPointPair? AttachSortingGroup(
            GameObject target,
            IReadOnlyNeoObjectLayerRuntime layer,
            INeoValueReference value,
            int sortingOrder)
        {
            if (value is not INeoSortingGroupSource source)
                return null;
            if (source.SortingGroup is not { } group)
                return null;

            var content = new GameObject("Content");
            content.transform.SetParent(target.transform, false);
            var sortingGroup = target.AddComponent<UnityEngine.Rendering.SortingGroup>();
            sortingGroup.sortAtRoot = group.SortAtRoot;
            ApplySorting(sortingGroup, layer.SortingLayerName, sortingOrder);
            return new SortPointPair(this, source, group, content.transform);
        }

        private void RenderObjectComposition(
            Transform parent,
            IReadOnlyNeoObjectLayerRuntime layer,
            INeoValueReference value,
            int sortingOrder,
            HashSet<string> visitedValueIds,
            int depth,
            ObjectVisibilityIndex visibility,
            List<RenderedObjectSprite> sprites,
            List<RenderedObjectCollider> colliders)
        {
            if (depth > NeoReadOnlyTileGridPrimitive.MaxCompositionDepth)
                return;
            if (value is not INeoObjectCompositionSource composition)
                return;

            var valueId = value.valueId;
            var hasValueId = !string.IsNullOrEmpty(valueId);
            if (hasValueId && !visitedValueIds.Add(valueId!))
            {
                return;
            }

            foreach (var child in composition.Children)
            {
                if (child == null)
                    continue;
                RenderObjectChild(
                    parent,
                    layer,
                    child,
                    sortingOrder,
                    visitedValueIds,
                    depth,
                    visibility,
                    sprites,
                    colliders);
            }

            if (hasValueId)
            {
                visitedValueIds.Remove(valueId!);
            }
        }

        private void RenderObjectChild(
            Transform parent,
            IReadOnlyNeoObjectLayerRuntime layer,
            INeoWorldObjectValue child,
            int sortingOrder,
            HashSet<string> visitedValueIds,
            int depth,
            ObjectVisibilityIndex visibility,
            List<RenderedObjectSprite> sprites,
            List<RenderedObjectCollider> colliders)
        {
            // A tile layer link flattens into its target layer's Tilemap
            // (NeoTileGridPrimitive.BuildTileLayerRecords), not under the object.
            if (child is INeoTileLayerLinkValue or INeoObjectLayerLinkValue)
                return;
            var childOffset = CellOffsetToLocalPosition(child.Position);
            var childRotation = RotationOf(child);

            if (child is INeoSpriteObjectValue leaf && IsLeafSprite(leaf))
            {
                var spriteGo = RenderSpriteChild(parent, layer, leaf, childOffset, childRotation, sortingOrder, sprites, colliders, followsPosition: true);
                visibility.Register(child, spriteGo);
                return;
            }

            var childRoot = new GameObject(
                string.IsNullOrWhiteSpace(child.Name) ? "Object" : child.Name);
            childRoot.transform.SetParent(parent, false);
            // Measured from this child's origin, like its collider.
            var sortPoint = AttachSortingGroup(childRoot, layer, child, sortingOrder);
            childRoot.transform.localPosition = childOffset + childRotation * (sortPoint?.Point ?? Vector3.zero);
            childRoot.transform.localRotation = childRotation;
            // Kept even when nothing under it draws, so every world object
            // answers TryGetGameObject. Registered before its children, so
            // lifecycle entries and spawn hooks run parents first.
            visibility.Register(child, childRoot, sortPoint: sortPoint);
            var content = sortPoint?.Content ?? childRoot.transform;
            // A sprite node's art is a child, as a placed sprite's is, so
            // the art's cell-span scale never reaches the node's children.
            if (child is INeoSpriteObjectValue spriteNode)
                RenderSpriteChild(content, layer, spriteNode, Vector3.zero, Quaternion.identity, sortingOrder, sprites, colliders: null);
            // The subtree is built even when the child is disabled, so a
            // runtime write can toggle it back on and so a clip playing through
            // it keeps resolving. Deactivation happens later still, once the
            // spawn hook has observed the built subtree.
            RenderObjectComposition(
                content,
                layer,
                child,
                sortingOrder,
                visitedValueIds,
                depth + 1,
                visibility,
                sprites,
                colliders);
            if (child is INeoColliderSource colliderSource)
                AddColliderBinding(colliders, childRoot, colliderSource, Vector2.zero, sortPoint);
        }

        /// <summary>
        /// A sprite with no children and no sorting group keeps its art on
        /// its own GameObject, scaled to its cell span. Any other sprite
        /// renders as an object node with its art on a child GameObject.
        /// </summary>
        private static bool IsLeafSprite(INeoSpriteObjectValue sprite)
        {
            if (sprite is INeoSortingGroupSource { SortingGroup: not null })
                return false;
            if (sprite is not INeoObjectCompositionSource composition)
                return true;
            var children = composition.Children;
            for (int i = 0; i < children.Count; i++)
            {
                if (children[i] != null)
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Renders one sprite object.
        /// </summary>
        /// <returns>
        /// The GameObject created, so the caller can register it for
        /// visibility. Always non-null.
        /// </returns>
        private GameObject RenderSpriteChild(
            Transform parent,
            IReadOnlyNeoObjectLayerRuntime layer,
            INeoSpriteObjectValue spriteObject,
            Vector3 localPosition,
            Quaternion localRotation,
            int sortingOrder,
            List<RenderedObjectSprite> sprites,
            List<RenderedObjectCollider>? colliders, bool followsPosition = false)
        {
            var name = spriteObject.Name;
            var sprite = spriteObject.Sprite;
            var cellSpan = CellSpanFromSize(spriteObject.Size);
            var go = new GameObject(
                string.IsNullOrWhiteSpace(name) ? (sprite != null ? sprite.name : "Sprite") : name);
            go.transform.SetParent(parent, false);
            var centerOffset = SpritePlacementOffset(spriteObject, cellSize);
            go.transform.localPosition = localPosition + localRotation * centerOffset;
            go.transform.localRotation = localRotation;
            var renderer = go.AddComponent<SpriteRenderer>();
            renderer.sprite = sprite != null ? sprite : null;
            ApplySpriteState(renderer, spriteObject);
            var boundsCollider = addSpriteBoundsColliders ? go.AddComponent<BoxCollider2D>() : null;
            ApplySpriteGeometry(renderer, cellSpan, boundsCollider);
            // Recorded so a later Sprite / FlipX / FlipY write on the same
            // value reaches this renderer (SyncObjectSprites).
            sprites.Add(new RenderedObjectSprite(spriteObject, renderer, cellSpan, boundsCollider, sortingOrder, followsPosition));
            // The pivot offset places sprite bounds at the authored cell corner.
            // Physical colliders measure from that corner rather than the art pivot.
            if (colliders != null && spriteObject is INeoColliderSource colliderSource)
                AddColliderBinding(colliders, go, colliderSource, -(Vector2)centerOffset, sortPoint: null, centeredSprite: spriteObject);
            // The authored order is an offset on the order derived from the
            // object's layer group, so an object layer's sorting order still
            // moves the sprite with it.
            ApplySorting(
                renderer,
                layer.SortingLayerName,
                sortingOrder + (spriteObject.SortingOrder ?? 0));

            return go;
        }

        private static void ApplySpriteState(
            SpriteRenderer renderer,
            INeoSpriteObjectValue spriteObject)
        {
            renderer.flipX = spriteObject.FlipX;
            renderer.flipY = spriteObject.FlipY;
            renderer.maskInteraction =
                NeoSpriteMaskInteractions.ToUnity(
                    NeoSpriteMaskInteractionOptions.FromOptionId(spriteObject.MaskInteraction));
        }

        private static void ApplySorting(
            Renderer renderer,
            string? sortingLayerName,
            int sortingOrder)
        {
            if (!string.IsNullOrWhiteSpace(sortingLayerName))
            {
                renderer.sortingLayerName = sortingLayerName;
            }

            renderer.sortingOrder = sortingOrder;
        }

        // SortingGroup is a Component, not a Renderer, so it needs its own
        // overload rather than a widened one — the tilemap path shares the
        // Renderer signature above.
        private static void ApplySorting(
            UnityEngine.Rendering.SortingGroup sortingGroup,
            string? sortingLayerName,
            int sortingOrder)
        {
            if (!string.IsNullOrWhiteSpace(sortingLayerName))
            {
                sortingGroup.sortingLayerName = sortingLayerName;
            }

            sortingGroup.sortingOrder = sortingOrder;
        }

        private Vector3 CellOffsetToLocalPosition(Vector2Int cell) =>
            new(cell.x * cellSize, cell.y * cellSize, 0f);

        // Same cell-to-local scale the collider's Offset gets; a Vector2 has
        // no depth.
        private Vector3 CellOffsetToLocalPosition(NeoReadOnlyVector2 position)
        {
            var cells = position.Value;
            return new Vector3(cells.x * cellSize, cells.y * cellSize, 0f);
        }

        private Vector3 CellOffsetToLocalPosition(NeoReadOnlyVector3 position) =>
            CellOffsetToLocalPosition(position.Value);

        private Vector3 CellOffsetToLocalPosition(Vector3 cells) => cells * cellSize;

        private static Quaternion RotationOf(INeoWorldObjectValue value)
        {
            var degrees = value.Rotation.Value;
            return degrees == Vector3.zero ? Quaternion.identity : Quaternion.Euler(degrees);
        }

        private static Vector3 CellSpanFromSize(NeoReadOnlyVector3 size)
        {
            var cells = size.Value;
            return new Vector3(
                PositiveOrFallback(cells.x, 1f),
                PositiveOrFallback(cells.y, 1f),
                cells.z);
        }

        private static Vector3 SpritePlacementOffset(INeoSpriteObjectValue value, float cellSize)
        {
            var span = CellSpanFromSize(value.Size);
            var offset = new Vector3(span.x * cellSize * .5f, span.y * cellSize * .5f, 0f);
            if (value.Sprite is { } sprite && sprite != null)
            {
                var bounds = sprite.bounds;
                offset.x -= (value.FlipX ? -bounds.center.x : bounds.center.x)
                    * span.x * cellSize / PositiveOrFallback(bounds.size.x, 1f);
                offset.y -= (value.FlipY ? -bounds.center.y : bounds.center.y)
                    * span.y * cellSize / PositiveOrFallback(bounds.size.y, 1f);
            }
            return offset;
        }

        private void ApplySpriteGeometry(SpriteRenderer renderer, Vector3 cellSpan, BoxCollider2D? boundsCollider)
        {
            var sprite = renderer.sprite;
            if (boundsCollider != null)
                boundsCollider.enabled = sprite != null;
            if (sprite == null)
            {
                renderer.transform.localScale = Vector3.one;
                return;
            }
            var bounds = sprite.bounds;
            var targetWidth = PositiveOrFallback(cellSpan.x, 1f) * cellSize;
            var targetHeight = PositiveOrFallback(cellSpan.y, 1f) * cellSize;
            var spriteWidth = PositiveOrFallback(bounds.size.x, 1f);
            var spriteHeight = PositiveOrFallback(bounds.size.y, 1f);
            renderer.transform.localScale = new Vector3(
                targetWidth / spriteWidth,
                targetHeight / spriteHeight,
                1f);
            if (boundsCollider != null)
            {
                boundsCollider.size = bounds.size;
                boundsCollider.offset = new Vector2(
                    renderer.flipX ? -bounds.center.x : bounds.center.x,
                    renderer.flipY ? -bounds.center.y : bounds.center.y);
            }
        }

        private static float PositiveOrFallback(float value, float fallback) =>
            value > 0f ? value : fallback;

        private IEnumerable<(Vector2Int Cell, NeoGeneratedClassValue? Value, TileBase? Cached)> RenderTiles(
            IReadOnlyNeoTileLayerRuntime layer, out int cellCount)
        {
            if (layer is NeoGeneratedTileLayerValue generated
                && ReferenceEquals(tileCacheClient, generated.BoundPrimitive.Client)
                && assetDatabase == null && generated.BoundPrimitive.Client.assetDatabase != null
                && generated.BoundPrimitive.VisibleRangeCells(layer.LayerId, out cellCount) is { } cells)
                return RenderRanges(generated, cells);

            return RenderProjections(NeoWorldLayerRuntimeSupport.EnumerateRenderTiles(layer, out cellCount));
        }

        private static IEnumerable<(Vector2Int, NeoGeneratedClassValue?, TileBase?)> RenderProjections(IEnumerable<NeoTileProjection> projections)
        {
            foreach (var projection in projections)
                yield return (projection.Cell, projection.Tile, null);
        }

        private IEnumerable<(Vector2Int, NeoGeneratedClassValue?, TileBase?)> RenderRanges(
            NeoGeneratedTileLayerValue layer, IEnumerable<Vector2Int> cells)
        {
            foreach (var cell in cells)
            {
                if (PlainRangeTile(layer, cell) is { } tile)
                    yield return (cell, null, tile);
                else if (layer.RenderProjection(cell) is { } resolved)
                    yield return (cell, resolved.Tile, null);
            }
        }

        private TileBase? PlainRangeTile(NeoGeneratedTileLayerValue layer, Vector2Int cell)
        {
            // Recheck the winner after yields and edits. A standalone
            // placement can cover part of an otherwise plain range.
            var grid = layer.BoundPrimitive;
            var client = grid.Client;
            if (assetDatabase != null || !ReferenceEquals(tileCacheClient, client)
                || grid.LookupCache.RenderRange(layer.LayerId, cell) is not { } range)
                return null;
            string classId = range.TypeAt(cell);
            if (tileBasesByClassId.TryGetValue(classId, out var cached))
                return cached;
            // A generated plain tile can supply the sprite without constructing
            // the class wrapper. Check the current declaration too, since a
            // project export can be newer than the imported Unity assets.
            var database = client.assetDatabase;
            if (database == null || database.TryGetTileEntryForClass(classId) is not { } entry
                || entry.TileBase is not Tile baked || baked == null || baked.sprite == null
                || !client.TryGetClass(classId, out var schema)
                || entry.ContentHash != NeoTileAssetFactory.ContentHash(classId, schema.updatedAt.ToString(), false))
                return null;
            var node = client.ResolveClassNode(classId);
            if (node.SurfaceMember("SmartTile")?.member is { } smart
                && (smart.valueId != null || !MemberValueFactory.IsLiteralNullClassDefault(smart)))
                return null;
            if (node.SurfaceMember("Sprite")?.member is not SpriteMember { valueId: null } field
                || field.defaultValue is not { value: { } sprite, init: null }
                || database.TryGetSprite(sprite.fileId, sprite.sliceIndex) != baked.sprite)
                return null;
            return CachePlainTile(client, classId, baked.sprite);
        }

        private Tile CachePlainTile(NeoClient client, string classId, Sprite sprite)
        {
            var tile = ScriptableObject.CreateInstance<Tile>();
            tile.name = $"Neo Tile - {classId}";
            tile.sprite = sprite;
            transientTileBases.Add(tile);
            tileBasesByClassId[classId] = tile;
            tileClasses[tile] = new TileClass(client, classId, false);
            return tile;
        }

        private TileBase? TileBaseFor(NeoGeneratedClassValue value)
        {
            if (!ReferenceEquals(tileCacheClient, value.Client))
            {
                throw new InvalidOperationException(
                    "A rendered tile must belong to the same NeoClient as its grid primitive.");
            }
            string? classId = value.classId;
            if (string.IsNullOrEmpty(classId))
                return null;
            if (tileBasesByClassId.TryGetValue(classId!, out var cached))
                return cached;

            bool smart = NeoTileAssetFactory.TryResolveSmartTile(value, out _);
            var tileBase = assetDatabase?.TryGetTileBaseForClass(classId!);
            if (tileBase != null)
            {
                if (tileBase is NeoRuleTile)
                    NeoTileAssetFactory.ConfigureRuntimeTileBase(tileBase, SmartTileMatcher);
            }
            else if (smart)
            {
                tileBase = NeoTileAssetFactory.CreateTransientTileBase(value, SmartTileMatcher);
                if (tileBase != null)
                    transientTileBases.Add(tileBase);
            }
            else
            {
                var sprite = NeoTileAssetFactory.ResolveSprite(value);
                if (sprite == null)
                    return null;
                return CachePlainTile(value.Client, classId!, sprite);
            }
            if (tileBase == null)
                return null;
            tileBasesByClassId[classId!] = tileBase;
            tileClasses[tileBase] = new TileClass(value.Client, classId!, smart);
            if (tileBase is NeoRuleTile ruleTile)
            {
                foreach (var group in ruleTile.AdditionalOrders)
                    CacheOrderedTile(tileBase, group.Order, ruleTile.CreateOrderedTile(group, SmartTileMatcher));
            }
            return tileBase;
        }

        private bool TileCacheBelongsToAnotherClient(NeoClient client) =>
            tileCacheClient != null && !ReferenceEquals(tileCacheClient, client);

        private void EnsureTileCacheClient(NeoClient client)
        {
            if (ReferenceEquals(tileCacheClient, client))
                return;
            ClearTileBaseCache();
            tileCacheClient = client;
            client.AttachRenderer(this);
        }

        private void ClearTileBaseCache()
        {
            // Both persistent assets and Unity's RuleTile cache can outlive
            // the tilemap. Release only this renderer's matcher.
            smartTileMatcher?.Detach();
            smartTileMatcher = null;
            foreach (var tileBase in transientTileBases)
            {
                if (tileBase == null)
                    continue;
                if (Application.isPlaying)
                {
                    UnityEngine.Object.Destroy(tileBase);
                }
                else
                {
                    UnityEngine.Object.DestroyImmediate(tileBase);
                }
            }
            transientTileBases.Clear();
            corners?.Release();
            corners = null;
            orderedTiles.Clear();
            tileBasesByClassId.Clear();
            tileClasses.Clear();
            tileCacheClient?.DetachRenderer(this);
            tileCacheClient = null;
        }

        private RendererSmartTileNeighborMatcher SmartTileMatcher =>
            smartTileMatcher ??= new RendererSmartTileNeighborMatcher(this);

        private void RefreshIfSmartTileChanged(
            Tilemap tilemap,
            Vector3Int position,
            TileBase? previousTile,
            TileBase? nextTile)
        {
            // Setting a different rule tile already refreshes it and every
            // neighbor whose rules read its cell.
            if (nextTile is RuleTile && !ReferenceEquals(previousTile, nextTile))
                return;
            if (RequiresManualRefresh(previousTile) || RequiresManualRefresh(nextTile))
            {
                RefreshTileAndNeighbors(tilemap, position);
                return;
            }

            for (int y = -1; y <= 1; y += 1)
            {
                for (int x = -1; x <= 1; x += 1)
                {
                    var neighborPosition = new Vector3Int(
                        position.x + x,
                        position.y + y,
                        position.z);
                    if (!RequiresManualRefresh(tilemap.GetTile(neighborPosition)))
                        continue;
                    tilemap.RefreshTile(neighborPosition);
                }
            }
        }

        private bool RequiresManualRefresh(TileBase? tileBase)
        {
            return tileBase != null &&
                tileClasses.TryGetValue(tileBase, out var type) && type.Smart;
        }

        /// <summary>
        /// Reads the authored collider off an object value. Size is in cells
        /// and must be positive on both axes; a collider with no usable size
        /// renders no <c>BoxCollider2D</c>.
        /// </summary>
        internal static bool TryResolveObjectColliderSpec(
            INeoColliderSource? source,
            out NeoBoxColliderSpec spec)
        {
            spec = default;
            if (source?.Collider is not { } collider)
                return false;

            var size = collider.Size.Value;
            if (size.x <= 0f || size.y <= 0f)
                return false;

            spec = new NeoBoxColliderSpec(
                size,
                collider.Offset?.Value ?? Vector2.zero,
                collider.IsTrigger ?? false);
            return true;
        }

        private void AddColliderBinding(
            List<RenderedObjectCollider> colliders,
            GameObject host,
            INeoColliderSource source,
            Vector2 origin,
            SortPointPair? sortPoint, INeoSpriteObjectValue? centeredSprite = null)
        {
            var binding = new RenderedObjectCollider(host, source, origin, sortPoint, centeredSprite);
            binding.Sync(cellSize);
            colliders.Add(binding);
        }

        private static void DestroyCompositionRoot(GameObject root)
        {
            if (Application.isPlaying)
            {
                UnityEngine.Object.Destroy(root);
                return;
            }
            UnityEngine.Object.DestroyImmediate(root);
        }

        // One class identity is shared by the primary tile and all its orders.
        // Resolve ancestry only when an inheritance rule first needs it.
        private sealed class TileClass
        {
            private readonly NeoClient client;
            private HashSet<string>? ancestors;

            public readonly string Id;
            public readonly bool Smart;
            public bool? CornerRules;

            public TileClass(NeoClient client, string id, bool smart)
            {
                this.client = client;
                Id = id;
                Smart = smart;
            }

            public bool Inherits(string? target)
            {
                if (string.IsNullOrEmpty(target))
                    return false;
                if (Id == target)
                    return true;
                if (ancestors == null)
                {
                    ancestors = new HashSet<string>(StringComparer.Ordinal);
                    var current = Id;
                    while (client.TryGetClass(current, out var schema) &&
                        !string.IsNullOrEmpty(schema.extendsClassId) && ancestors.Add(schema.extendsClassId!))
                    {
                        current = schema.extendsClassId!;
                    }
                }
                return ancestors.Contains(target!);
            }
        }

        private bool MatchesSmartTileNeighbor(NeoRuleTileNeighbor neighbor, TileBase? other)
        {
            var type = other is null ? null : tileClasses.GetValueOrDefault(other);
            return neighbor.Kind switch
            {
                NeoSmartTileNeighborKind.DontCare => true,
                NeoSmartTileNeighborKind.ExactTile => type != null && type.Id == neighbor.TileClassId,
                NeoSmartTileNeighborKind.NotExactTile => type == null || type.Id != neighbor.TileClassId,
                NeoSmartTileNeighborKind.InheritsFromClass => type != null && type.Inherits(neighbor.TileClassId),
                NeoSmartTileNeighborKind.NotInheritsFromClass => type == null || !type.Inherits(neighbor.TileClassId),
                _ => false,
            };
        }

        private static void ClearChildren(Transform parent)
        {
            for (int index = parent.childCount - 1; index >= 0; index -= 1)
            {
                var child = parent.GetChild(index).gameObject;
                if (Application.isPlaying)
                {
                    UnityEngine.Object.Destroy(child);
                }
                else
                {
                    UnityEngine.Object.DestroyImmediate(child);
                }
            }
        }

        private static Tilemap CreateVisualMap(Tilemap primary, string name, int order)
        {
            var original = primary.GetComponent<TilemapRenderer>();
            var child = new GameObject(name) { layer = primary.gameObject.layer };
            child.transform.SetParent(primary.transform, false);
            var map = child.AddComponent<Tilemap>();
            map.tileAnchor = primary.tileAnchor;
            map.orientation = primary.orientation;
            map.orientationMatrix = primary.orientationMatrix;
            map.color = primary.color;
            map.animationFrameRate = primary.animationFrameRate;
            var renderer = child.AddComponent<TilemapRenderer>();
            renderer.enabled = original.enabled;
            renderer.mode = original.mode;
            renderer.sortOrder = original.sortOrder;
            renderer.sharedMaterial = original.sharedMaterial;
            renderer.maskInteraction = original.maskInteraction;
            renderer.sortingLayerID = original.sortingLayerID;
            renderer.sortingOrder = order;
            return map;
        }

        // Unity's automatic chunk bounds cover sprites larger than a cell but
        // not the tile anchor, so an offset layer's edge tiles were culled
        // while still on screen. Pad by the offset on top of any padding the
        // provider chose; UpdateChunkCulling adds sprite overhang.
        private static Vector3 PadChunkCulling(Tilemap map, TilemapRenderer renderer, Vector2 offset)
        {
            var cell = CellSizeOf(map);
            var floor = new Vector3(Mathf.Abs(offset.x) * cell.x, Mathf.Abs(offset.y) * cell.y, 0f);
            if (renderer.detectChunkCullingBounds == TilemapRenderer.DetectChunkCullingBounds.Manual)
                floor += renderer.chunkCullingBounds;
            renderer.detectChunkCullingBounds = TilemapRenderer.DetectChunkCullingBounds.Manual;
            renderer.chunkCullingBounds = floor;
            return floor;
        }

        // A late visual map starts from the layer's current padding.
        private static void ShareChunkCulling(TileLayerTargetRegistration registration, Tilemap map)
        {
            if (registration.CullingFloor == null)
                return;
            var renderer = map.GetComponent<TilemapRenderer>();
            renderer.detectChunkCullingBounds = TilemapRenderer.DetectChunkCullingBounds.Manual;
            renderer.chunkCullingBounds = registration.Target.Tilemap.GetComponent<TilemapRenderer>().chunkCullingBounds;
        }

        private static Vector3 CellSizeOf(Tilemap map) =>
            map.layoutGrid != null ? map.layoutGrid.cellSize : Vector3.one;

        // Runs once per content change, never per frame. Measures only the
        // distinct sprites each map uses, the same input Unity's Auto mode reads.
        private void UpdateChunkCulling(TileLayerTargetRegistration registration)
        {
            if (registration.CullingFloor is not { } padding)
                return;
            var primary = registration.Target.Tilemap;
            AddSpriteOverhang(primary, ref padding);
            if (registration.AdditionalMaps != null)
            {
                foreach (var map in registration.AdditionalMaps.Values)
                    AddSpriteOverhang(map, ref padding);
            }
            if (registration.FringeMaps != null)
            {
                foreach (var map in registration.FringeMaps.Values)
                    AddSpriteOverhang(map, ref padding);
            }

            SetChunkCulling(primary, padding);
            if (registration.AdditionalMaps != null)
            {
                foreach (var map in registration.AdditionalMaps.Values)
                    SetChunkCulling(map, padding);
            }
            if (registration.FringeMaps != null)
            {
                foreach (var map in registration.FringeMaps.Values)
                    SetChunkCulling(map, padding);
            }
        }

        private void AddSpriteOverhang(Tilemap map, ref Vector3 padding)
        {
            int count = map.GetUsedSpritesCount();
            if (usedSprites.Length < count)
                usedSprites = new Sprite[Mathf.NextPowerOfTwo(count)];
            map.GetUsedSpritesNonAlloc(usedSprites);
            var cell = CellSizeOf(map);
            var pivot = Vector3.Scale(map.tileAnchor, cell);
            for (int i = 0; i < count; i++)
            {
                var sprite = usedSprites[i];
                if (sprite == null)
                    continue;
                var min = pivot + sprite.bounds.min;
                var max = pivot + sprite.bounds.max;
                padding.x = Mathf.Max(padding.x, Mathf.Max(-min.x, max.x - cell.x));
                padding.y = Mathf.Max(padding.y, Mathf.Max(-min.y, max.y - cell.y));
            }
            Array.Clear(usedSprites, 0, count);
        }

        private static void SetChunkCulling(Tilemap map, Vector3 padding)
        {
            var renderer = map.GetComponent<TilemapRenderer>();
            if (renderer.chunkCullingBounds != padding)
                renderer.chunkCullingBounds = padding;
        }

        private void EnsureSortingOrders(
            TileLayerTargetRegistration registration,
            TileBase tile,
            Dictionary<Vector2Int, TileBase>? rendered = null)
        {
            if (registration.HalfOffset)
            {
                if (IsCornerTile(tile))
                    registration.UsesCorners = true;
                else
                    registration.HasOtherRules = true;
            }
            if (tile is not NeoRuleTile smart || smart.AdditionalOrders.Count == 0)
                return;

            var primary = registration.Target.Tilemap;
            var maps = registration.AdditionalMaps ??= new();
            for (int index = 0; index < smart.AdditionalOrders.Count; index++)
            {
                var order = smart.AdditionalOrders[index].Order;
                if (maps.ContainsKey(order))
                    continue;

                var original = primary.GetComponent<TilemapRenderer>();
                if (maps.Count == 0)
                {
                    if (!primary.TryGetComponent<UnityEngine.Rendering.SortingGroup>(out var group))
                        group = primary.gameObject.AddComponent<UnityEngine.Rendering.SortingGroup>();
                    group.enabled = true;
                    group.sortingLayerID = original.sortingLayerID;
                    group.sortingOrder = original.sortingOrder;
                    original.sortingOrder = 0;
                    if (registration.FringeMaps != null && registration.FringeMaps.TryGetValue(primary, out var fringe))
                        fringe.GetComponent<TilemapRenderer>().sortingOrder = 0;
                }

                var map = CreateVisualMap(primary, $"Smart tiles ({order})", order);
                ShareChunkCulling(registration, map);
                maps.Add(order, map);

                // A live edit may introduce a new order.
                // Seed previously rendered cells so neighbor reads see the whole layer.
                if (rendered == null || rendered.Count == 0)
                    continue;
                var cells = new Vector3Int[rendered.Count];
                var tiles = new TileBase[rendered.Count];
                int i = 0;
                foreach (var pair in rendered)
                {
                    cells[i] = (Vector3Int)pair.Key;
                    tiles[i++] = registration.UsesCorners
                        ? ResolveCorner(new Corner(rendered, pair.Key), order)!
                        : OrderedTile(pair.Value, order);
                }
                SetTileBatch(map, cells, tiles, cells.Length);
            }
        }

        private NeoRuleTile OrderedTile(TileBase primary, int order)
        {
            if (orderedTiles.TryGetValue((primary, order), out var cached))
                return cached;

            // A class without art at this order still participates in neighbor
            // conditions. Its empty RuleTile also refreshes dependent cells.
            var tile = ScriptableObject.CreateInstance<NeoRuleTile>();
            tile.m_DefaultColliderType = Tile.ColliderType.None;
            tile.Configure(SmartTileMatcher);
            CacheOrderedTile(primary, order, tile);
            return tile;
        }

        private void CacheOrderedTile(TileBase primary, int order, NeoRuleTile tile)
        {
            transientTileBases.Add(tile);
            tileClasses[tile] = tileClasses[primary];
            orderedTiles.Add((primary, order), tile);
        }

        private void SetOrderedTiles(TileLayerTargetRegistration registration, Vector3Int cell, TileBase? previous, TileBase? primary)
        {
            if (registration.AdditionalMaps == null)
                return;
            foreach (var pair in registration.AdditionalMaps)
            {
                var tile = primary == null ? null : OrderedTile(primary, pair.Key);
                pair.Value.SetTile(cell, tile);
                // Distinct primary tiles always have distinct per-order RuleTiles.
                // Unity refreshes those swaps. Reuse the primary identity for
                // same-tile refresh and removal instead of reading the map again.
                if (primary == null || ReferenceEquals(previous, primary))
                    RefreshIfSmartTileChanged(pair.Value, cell, primary == null ? previous : tile, tile);
            }
        }

        private static void CompressBounds(TileLayerTargetRegistration registration)
        {
            registration.Target.Tilemap.CompressBounds();
            if (registration.AdditionalMaps == null)
                return;
            foreach (var map in registration.AdditionalMaps.Values)
                map.CompressBounds();
        }

        private void SetTileBatch(Tilemap map, Vector3Int[] cells, TileBase[] tiles, int count)
        {
            if (count == 0)
                return;
            if (count != cells.Length)
                Array.Resize(ref cells, count);
            if (count != tiles.Length)
                Array.Resize(ref tiles, count);
            if (smartTileMatcher == null)
                map.SetTiles(cells, tiles);
            else
                smartTileMatcher.Populate(map, cells, tiles);
        }

        private static async Awaitable YieldNextFrameAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Application.isPlaying)
            {
                await Awaitable.NextFrameAsync(token);
            }
        }

        private static void RefreshTileAndNeighbors(Tilemap tilemap, Vector3Int position)
        {
            for (int y = -1; y <= 1; y += 1)
            {
                for (int x = -1; x <= 1; x += 1)
                {
                    tilemap.RefreshTile(new Vector3Int(
                        position.x + x,
                        position.y + y,
                        position.z));
                }
            }
        }

        private sealed class NeoTileGridRenderSession : IDisposable
        {
            private readonly NeoTileGridRenderer owner;
            private readonly List<IDisposable> subscriptions = new();
            private bool disposed;

            public NeoTileGridRenderSession(
                NeoTileGridRenderer owner,
                INeoTileGridContent content)
            {
                this.owner = owner ?? throw new ArgumentNullException(nameof(owner));
                Content = content ?? throw new ArgumentNullException(nameof(content));
                Content.Primitive.Renderer = owner;

                subscriptions.Add(Content.OnChanged(owner.HandleGridChanged));

            }

            public INeoTileGridContent Content
            {
                get;
            }

            public void Dispose()
            {
                if (disposed)
                    return;
                disposed = true;
                foreach (var subscription in subscriptions)
                {
                    subscription.Dispose();
                }
                subscriptions.Clear();
                if (ReferenceEquals(Content.Primitive.Renderer, owner))
                {
                    Content.Primitive.Renderer = null;
                }
            }
        }

        internal sealed class RendererSmartTileNeighborMatcher
            : INeoSmartTileNeighborMatcher
        {
            private NeoTileGridRenderer? owner;

            private Tilemap? filling;
            private TileBase[] used = Array.Empty<TileBase>();
            private readonly HashSet<Vector3Int> offsets = new();

            public RendererSmartTileNeighborMatcher(NeoTileGridRenderer owner)
            {
                this.owner = owner ?? throw new ArgumentNullException(nameof(owner));
            }

            public bool Matches(NeoRuleTileNeighbor neighbor, TileBase? other) =>
                owner?.MatchesSmartTileNeighbor(neighbor, other) ?? false;

            // Unity's RuleTile scans the used tiles on every refresh. During
            // SetTiles all new cells already refresh themselves. Only earlier
            // batches can have dependents, so collect their offsets once.
            internal void Populate(Tilemap map, Vector3Int[] cells, TileBase[] tiles)
            {
                if (filling != null)
                {
                    map.SetTiles(cells, tiles);
                    return;
                }
                int count = map.GetUsedTilesCount();
                if (used.Length < count)
                    used = new TileBase[count];
                if (count > 0)
                {
                    count = map.GetUsedTilesNonAlloc(used);
                    for (int i = 0; i < count; ++i)
                    {
                        if (used[i] is RuleTile rule)
                            offsets.UnionWith(rule.neighborPositions);
                        else if (used[i] is RuleOverrideTile { m_Tile: { } original })
                            offsets.UnionWith(original.neighborPositions);
                    }
                    Array.Clear(used, 0, count);
                }
                filling = map;
                try
                {
                    map.SetTiles(cells, tiles);
                    // Plain tiles have no RuleTile callback. A smart tile in an
                    // earlier batch can still depend on a newly placed plain tile.
                    if (offsets.Count != 0)
                    {
                        for (int i = 0; i < tiles.Length; i++)
                        {
                            if (tiles[i] is not Tile)
                                continue;
                            foreach (var offset in offsets)
                            {
                                var cell = cells[i] - offset;
                                if (map.GetTile(cell) is NeoRuleTile)
                                    map.RefreshTile(cell);
                            }
                        }
                    }
                }
                finally
                {
                    filling = null;
                    offsets.Clear();
                }
            }

            // A pure corner layer explicitly updates its four affected anchors.
            // Avoid RuleTile scanning every used tile and rebuilding its neighbor
            // cache on each change in the set of clipped sprites.
            internal void SetCorner(Tilemap map, Vector3Int position, TileBase? tile)
            {
                var previous = filling;
                filling = map;
                try
                {
                    map.SetTile(position, tile);
                }
                finally
                {
                    filling = previous;
                }
            }

            internal bool TryRefreshBatch(Vector3Int position, ITilemap tilemap)
            {
                if (ReferenceEquals(filling, null) || !ReferenceEquals(filling, tilemap.GetComponent<Tilemap>()))
                    return false;

                tilemap.RefreshTile(position);
                foreach (var offset in offsets)
                    tilemap.RefreshTile(position - offset);
                return true;
            }

            public void Detach() => owner = null;
        }
    }

    internal readonly struct NeoBoxColliderSpec : IEquatable<NeoBoxColliderSpec>
    {
        public NeoBoxColliderSpec(Vector2 size, Vector2 offset, bool isTrigger)
        {
            Size = size;
            Offset = offset;
            IsTrigger = isTrigger;
        }

        public Vector2 Size
        {
            get;
        }
        public Vector2 Offset
        {
            get;
        }
        public bool IsTrigger
        {
            get;
        }

        public bool Equals(NeoBoxColliderSpec other) =>
            Size == other.Size && Offset == other.Offset && IsTrigger == other.IsTrigger;

        public override bool Equals(object? obj) => obj is NeoBoxColliderSpec other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(Size, Offset, IsTrigger);
    }
}
