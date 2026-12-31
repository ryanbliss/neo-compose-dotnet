// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.IO;
using System.Linq;

namespace NeoCompose.Unity.Editor
{
    public static class NeoComposePathUtility
    {
        public static bool TryNormalizeAssetDirectory(string path, out string normalized, out string error)
        {
            normalized = NormalizeSeparators(path ?? "").Trim();
            error = "";

            if (string.IsNullOrWhiteSpace(normalized))
            {
                error = "Directory path cannot be empty.";
                return false;
            }

            if (Path.IsPathRooted(normalized))
            {
                error = $"Directory path must be project-relative under Assets/: {path}";
                return false;
            }

            normalized = string.Join("/", normalized.Split('/').Where(part => part.Length > 0 && part != "."));
            if (normalized != "Assets" && !normalized.StartsWith("Assets/", System.StringComparison.Ordinal))
            {
                error = $"Directory path must start with Assets/: {path}";
                return false;
            }

            foreach (var segment in normalized.Split('/'))
            {
                if (segment == "..")
                {
                    error = $"Directory path cannot contain '..': {path}";
                    return false;
                }
            }

            return true;
        }

        public static bool TryNormalizeResourcesDirectory(string path, out string normalized, out string error)
        {
            if (!TryNormalizeAssetDirectory(path, out normalized, out error))
            {
                return false;
            }

            if (normalized != "Assets/Resources" && !normalized.StartsWith("Assets/Resources/", System.StringComparison.Ordinal))
            {
                error = $"Directory path must be under Assets/Resources/: {path}";
                return false;
            }

            return true;
        }

        public static bool TryNormalizeStreamingAssetsDirectory(string path, out string normalized, out string error)
        {
            if (!TryNormalizeAssetDirectory(path, out normalized, out error))
            {
                return false;
            }

            if (normalized != "Assets/StreamingAssets" && !normalized.StartsWith("Assets/StreamingAssets/", System.StringComparison.Ordinal))
            {
                error = $"Directory path must be under Assets/StreamingAssets/: {path}";
                return false;
            }

            return true;
        }

        public static string CombineAssetPath(string assetDirectory, string fileName)
        {
            return $"{assetDirectory.TrimEnd('/')}/{fileName}";
        }

        public static string NormalizeSeparators(string path)
        {
            return path.Replace('\\', '/');
        }
    }
}
