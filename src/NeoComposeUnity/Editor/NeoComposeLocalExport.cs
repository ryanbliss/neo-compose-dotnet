// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.IO;
using NeoCompose.Runtime;
using NeoCompose.Runtime.Json;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NeoCompose.Unity.Editor
{
    /// <summary>
    /// Reads the <c>metadata.localExport</c> stamp a local <c>neo export</c>
    /// writes into <c>project.json</c> (P101 §4).
    /// </summary>
    internal static class NeoComposeLocalExport
    {
        private static string cachedPath = "";
        private static (DateTime, long) cachedProject;
        private static (DateTime, long) cachedSidecar;

        private static bool cachedLocal;
        private static string cachedWorkspaceRoot = "";

        private static (DateTime, long) Stamp(string path)
        {
            var file = new FileInfo(path);
            return file.Exists ? (file.LastWriteTimeUtc, file.Length) : default;
        }

        /// <summary>
        /// Whether the <c>project.json</c> in <paramref name="config"/>'s
        /// directory is a local export. Always reads the stamp for builds.
        /// </summary>
        internal static bool IsLocal(string projectRoot, NeoComposeConfig config)
        {
            // A build must read the actual stamp, even after a checkout that
            // preserved both the size and modification time.
            string path = ProjectPath(projectRoot, config);
            return File.Exists(path) && ReadLocalExport(path);
        }

        private static string ProjectPath(string projectRoot, NeoComposeConfig config) =>
            Path.Combine(projectRoot, config.projectJsonDirectory, NeoComposeEditorDefaults.ProjectJsonFileName);

        /// <summary>
        /// <see cref="IsLocal"/>, plus the workspace the local export came
        /// from, as its sidecar names it.
        /// </summary>
        internal static bool TryGetLocalWorkspace(
            string projectRoot,
            NeoComposeConfig config,
            out string workspaceRoot)
        {
            string path = ProjectPath(projectRoot, config);
            var project = Stamp(path);
            workspaceRoot = "";
            if (project == default)
            {
                cachedPath = "";
                return false;
            }
            bool changed = cachedPath != path || cachedProject != project;
            bool local = changed ? ReadLocalExport(path) : cachedLocal;
            var sidecar = local ? Stamp(Path.Combine(projectRoot, NeoComposeExportIngest.SidecarPath)) : default;
            if (changed || sidecar != cachedSidecar)
            {
                cachedWorkspaceRoot = local
                    ? NeoComposeExportIngest.ReadSidecar(projectRoot)?.workspaceRoot ?? ""
                    : "";
                cachedLocal = local;
                cachedPath = path;
                cachedProject = project;
                cachedSidecar = sidecar;
            }

            workspaceRoot = cachedWorkspaceRoot;
            return cachedLocal;
        }

        /// <summary>Reads only <c>metadata</c>, which the CLI writes first.</summary>
        private static bool ReadLocalExport(string path)
        {
            using var stream = File.OpenText(path);
            using var reader = new JsonTextReader(stream) { MaxDepth = NeoInterningJsonReader.MaxReadDepth };
            if (!reader.Read() || reader.TokenType != JsonToken.StartObject)
                return false;
            while (reader.Read() && reader.TokenType == JsonToken.PropertyName)
            {
                if ((string?)reader.Value != "metadata")
                {
                    reader.Skip();
                    continue;
                }

                reader.Read();
                return JObject.Load(reader).Value<bool?>("localExport") == true;
            }

            return false;
        }
    }
}
