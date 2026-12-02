// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;

namespace NeoCompose.Runtime.Json
{
    /// <summary>
    /// Reads JSON with every short string and property name interned. The
    /// same id parsed from the project, a partition or a save — and the
    /// generated code's literals — is then one instance, so the runtime's
    /// id comparisons and dictionary probes succeed on reference equality
    /// instead of comparing characters.
    /// </summary>
    internal sealed class NeoInterningJsonReader : JsonTextReader
    {
        // Ids, names and enum options. Longer strings are prose and code.
        private const int MaxInternedLength = 64;

        // Cache each short string once per read instead of repeatedly probing
        // the global intern pool. Authored strings remain globally interned;
        // save-only strings stay local so player data is not retained forever.
        private readonly Dictionary<string, string> pool;
        private readonly bool saving;

        private NeoInterningJsonReader(string json, Dictionary<string, string>? savePool)
            : base(new StringReader(json))
        {
            pool = savePool ?? new Dictionary<string, string>(StringComparer.Ordinal);
            saving = savePool is not null;
        }

        /// <summary>
        /// The deepest a project, partition or save may nest. Compose refuses
        /// to export a project deeper than this
        /// (<c>UNITY_SDK_MAX_JSON_DEPTH</c>) and compiles a body at most 64
        /// levels below it. Json.NET's default is 64.
        /// </summary>
        internal const int MaxReadDepth = 256;

        internal static readonly JsonSerializerSettings ProjectSettings = new() { MaxDepth = MaxReadDepth };

        /// <summary>
        /// Converts parsed rows to typed values at <see cref="MaxReadDepth"/>.
        /// A parameterless <c>ToObject</c> reads at Json.NET's default of 64
        /// and throws on a deep compiled body. Built per call with
        /// <c>CreateDefault</c>, as that <c>ToObject</c> was, so a game's
        /// <see cref="JsonConvert.DefaultSettings"/> still apply.
        /// </summary>
        internal static JsonSerializer ProjectSerializer => JsonSerializer.CreateDefault(ProjectSettings);

        internal static T? Deserialize<T>(string json, JsonSerializerSettings? settings = null) =>
            Deserialize<T>(new NeoInterningJsonReader(json, null), settings ?? ProjectSettings);

        /// <summary>
        /// <see cref="Deserialize{T}"/> for save JSON: strings the process
        /// already interned are reused, and the save's others are shared
        /// only within this read.
        /// </summary>
        internal static T? DeserializeSave<T>(string json, JsonSerializerSettings? settings = null) =>
            Deserialize<T>(new NeoInterningJsonReader(json, new Dictionary<string, string>(StringComparer.Ordinal)), settings ?? ProjectSettings);

        private static T? Deserialize<T>(NeoInterningJsonReader reader, JsonSerializerSettings? settings)
        {
            using (reader)
            {
                JsonSerializer serializer = JsonSerializer.CreateDefault(settings);
                serializer.CheckAdditionalContent = true;
                return serializer.Deserialize<T>(reader);
            }
        }

        private string Intern(string value)
        {
            if (pool.TryGetValue(value, out string? pooled))
                return pooled;
            string shared = saving ? string.IsInterned(value) ?? value : string.Intern(value);
            pool.Add(value, shared);
            return shared;
        }

        public override bool Read()
        {
            if (!base.Read())
                return false;
            if (TokenType is JsonToken.String or JsonToken.PropertyName
                && Value is string { Length: <= MaxInternedLength } value)
                SetToken(TokenType, Intern(value), false);
            return true;
        }

        public override string? ReadAsString()
        {
            string? value = base.ReadAsString();
            if (TokenType != JsonToken.String || value is not { Length: <= MaxInternedLength })
                return value;
            value = Intern(value);
            SetToken(JsonToken.String, value, false);
            return value;
        }
    }
}
