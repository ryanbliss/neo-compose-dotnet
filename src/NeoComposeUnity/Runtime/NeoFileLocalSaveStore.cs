// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace NeoCompose.Runtime
{
    /// <summary>
    /// The default durable <see cref="INeoLocalSaveStore"/>: a folder of
    /// <c>save-{customId}.json</c> files. This is what <see cref="NeoProjectStore"/>
    /// uses when no local store is supplied, writing under
    /// <see cref="Application.persistentDataPath"/>.
    /// </summary>
    /// <remarks>
    /// Save ids and user keys are single file names without directory separators.
    /// The <c>save-</c> prefix is reserved for saves and cannot start a user key.
    /// All operations are async to match the save stack; commits write on a
    /// background thread and the rest complete synchronously. Developers on
    /// platforms without file IO can supply their own
    /// <see cref="INeoLocalSaveStore"/> instead.
    /// </remarks>
    public sealed class NeoFileLocalSaveStore : INeoLocalSaveStore
    {
        private const string FilePrefix = "save-";
        private const string FileExtension = ".json";

        private readonly string directory;
        private readonly object writeGate = new();
        // Two stores can point at the same directory. Only background writers
        // take this gate, never a read, a listing, or a delete.
        private static readonly object StagingGate = new();

        /// <summary>The directory containing this store's save files.</summary>
        public string DirectoryPath => directory;

        // Content committed but not yet on disk, by file path. Reads see it
        // immediately, and a background write lands only while its content is
        // still the newest, so writes and deletes keep their call order.
        private readonly Dictionary<string, (string content, object token)> pendingWrites = new();

        /// <param name="directory">
        /// The folder saves are written to; defaults to
        /// <see cref="Application.persistentDataPath"/> when null or empty.
        /// </param>
        public NeoFileLocalSaveStore(string? directory = null)
        {
            this.directory = Path.GetFullPath(string.IsNullOrWhiteSpace(directory)
                ? Application.persistentDataPath
                : directory!);
            Directory.CreateDirectory(this.directory);
        }

        private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();

        private static void ValidateKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key) || key.IndexOfAny(InvalidNameChars) >= 0)
                throw new System.ArgumentException("A local store key must be a single file name.", nameof(key));
        }

        private string PathFor(string customId)
        {
            ValidateKey(customId);
            return Path.Combine(directory, $"{FilePrefix}{customId}{FileExtension}");
        }

        private string UserPathFor(string key)
        {
            ValidateKey(key);
            if (key.StartsWith(FilePrefix, System.StringComparison.OrdinalIgnoreCase))
                throw new System.ArgumentException("User keys cannot use the save file prefix.", nameof(key));
            return Path.Combine(directory, $"{key}{FileExtension}");
        }

        private static string? SaveIdFor(string path)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            if (!name.StartsWith(FilePrefix, System.StringComparison.Ordinal))
                return null;
            string id = name.Substring(FilePrefix.Length);
            return string.IsNullOrWhiteSpace(id) ? null : id;
        }

        public Awaitable<IReadOnlyList<string>> ListSaveIdsAsync()
        {
            lock (writeGate)
            {
                IEnumerable<string> written = Directory.Exists(directory)
                    ? Directory.GetFiles(directory, $"{FilePrefix}*{FileExtension}")
                    : System.Array.Empty<string>();
                var ids = new List<string>();
                var seen = new HashSet<string>(System.StringComparer.Ordinal);
                foreach (var path in written)
                    if (SaveIdFor(path) is string id && seen.Add(id))
                        ids.Add(id);
                foreach (var path in pendingWrites.Keys)
                    if (SaveIdFor(path) is string id && seen.Add(id))
                        ids.Add(id);
                return NeoAwaitable.FromResult<IReadOnlyList<string>>(ids);
            }
        }

        public Awaitable<string?> LoadSaveAsync(string customId) => NeoAwaitable.FromResult(ReadSave(customId));

        internal string? ReadSave(string customId) => Read(PathFor(customId));

        /// <summary>
        /// Writes on a background thread and completes on the main thread,
        /// so a large save never stalls a frame. A later commit or delete of
        /// the same save supersedes a write still in flight.
        /// </summary>
        public Awaitable CommitSaveAsync(string customId, string content) =>
            Write(PathFor(customId), content);

        public Awaitable DeleteSaveAsync(string customId)
        {
            string path = PathFor(customId);
            lock (writeGate)
            {
                pendingWrites.Remove(path);
                if (File.Exists(path))
                    File.Delete(path);
            }
            return NeoAwaitable.Completed();
        }

        public Awaitable<string?> LoadUserAsync(string key) => NeoAwaitable.FromResult(Read(UserPathFor(key)));

        public Awaitable CommitUserAsync(string key, string content) =>
            Write(UserPathFor(key), content);

        private string? Read(string path)
        {
            lock (writeGate)
            {
                if (pendingWrites.TryGetValue(path, out var pending))
                    return pending.content;
                return File.Exists(path) ? File.ReadAllText(path) : null;
            }
        }

        private async Awaitable Write(string path, string content)
        {
            object token = new();
            lock (writeGate)
                pendingWrites[path] = (content, token);
            await Awaitable.BackgroundThreadAsync();
            try
            {
                lock (StagingGate)
                    Publish(path, content, token);
            }
            finally
            {
                await Awaitable.MainThreadAsync();
            }
        }

        private void Publish(string path, string content, object token)
        {
            bool IsCurrent() =>
                pendingWrites.TryGetValue(path, out var newest) && newest.token == token;

            lock (writeGate)
            {
                if (!IsCurrent())
                    return;
            }

            // Reuse the same staging name after an interrupted write, without
            // adding a suffix to a potentially full-length file name.
            string staging = Path.Combine(directory, ".neo-pending");
            string temporary = Path.Combine(staging, Path.GetFileName(path));
            bool published = false;
            try
            {
                Directory.CreateDirectory(staging);
                File.WriteAllText(temporary, content);
                lock (writeGate)
                {
                    if (!IsCurrent())
                        return;
                    if (File.Exists(path))
                        File.Replace(temporary, path, null);
                    else
                        File.Move(temporary, path);
                    published = true;
                    pendingWrites.Remove(path);
                }
            }
            finally
            {
                if (!published)
                {
                    lock (writeGate)
                    {
                        if (IsCurrent())
                            pendingWrites.Remove(path);
                    }
                    if (File.Exists(temporary))
                        File.Delete(temporary);
                }
            }
        }
    }
}
