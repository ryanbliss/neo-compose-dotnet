// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using UnityEngine;
using UnityEngine.Tilemaps;

namespace NeoCompose.Runtime
{
    /// <summary>Typed sprite candidates emitted by the project generator.</summary>
    public interface INeoTileSpriteSource
    {
        int SpriteCount
        {
            get;
        }
        Sprite? ResolveTileSprite(int index);
    }

    /// <summary>
    /// Shared tile preview/renderer asset creation helpers. Editor sync uses this
    /// to persist Tile/RuleTile assets, while the runtime renderer uses the same
    /// logic as a fallback when editor-generated assets are missing.
    /// </summary>
    public static class NeoTileAssetFactory
    {
        internal static string ContentHash(string classId, string updatedAt, bool smart) =>
            $"{classId}:{updatedAt}:{(smart ? "rule" : "tile")}";

        public static TileBase? CreateTransientTileBase(
            NeoGeneratedClassValue value,
            INeoSmartTileNeighborMatcher? matcher = null)
        {
            if (value == null)
                throw new ArgumentNullException(nameof(value));
            var fallbackSprite = ResolveSprite(value);
            if (TryResolveSmartTile(value, out var smartTile))
            {
                return NeoSmartTileRuleTileConverter.ToRuleTile(
                    smartTile,
                    matcher,
                    fallbackSprite,
                    // `This`/`NotThis` are definition identity, not asset
                    // identity: the tile's own class id is what a neighbor is
                    // compared against, matching the web's
                    // `ISmartTileNeighborContext` contract.
                    value.classId);
            }

            if (fallbackSprite == null)
                return null;
            var tile = ScriptableObject.CreateInstance<Tile>();
            tile.name = $"Neo Tile - {fallbackSprite.name}";
            tile.sprite = fallbackSprite;
            return tile;
        }

        public static void ConfigureRuntimeTileBase(
            TileBase tileBase,
            INeoSmartTileNeighborMatcher? matcher)
        {
            if (tileBase is NeoRuleTile neoRuleTile)
            {
                neoRuleTile.Configure(matcher);
            }
        }

        public static bool TryResolveSmartTile(
            NeoGeneratedClassValue value,
            out INeoSmartTile smartTile)
        {
            if (value is INeoSmartTileSource source && source.SmartTile is { } resolved)
            {
                smartTile = resolved;
                return true;
            }

            smartTile = null!;
            return false;
        }

        public static Sprite? PreviewSprite(NeoReadOnlySprite? value) => value?.ResolveOrNull();

        public static Sprite? PreviewSprite(Sprite? value) => value;

        public static Sprite? ResolveSprite(NeoGeneratedClassValue value)
        {
            if (value is not INeoTileSpriteSource source)
                return null;
            for (int index = 0; index < source.SpriteCount; index++)
            {
                try
                {
                    var sprite = source.ResolveTileSprite(index);
                    if (sprite != null)
                        return sprite;
                }
                catch (Exception error) when (error is InvalidOperationException or NeoScript.NSGetterRuntimeError)
                {
                    // A required or computed sprite can be unavailable during sync.
                }
            }
            return null;
        }
    }
}
