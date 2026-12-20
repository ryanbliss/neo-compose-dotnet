// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using Newtonsoft.Json;

namespace NeoCompose.Runtime.Json
{
    public class ProjectLocalizationExport
    {
        public int schemaVersion;
        public string mainLocale = null!;
        public ProjectLocalizationLocale[] supportedLocales = System.Array.Empty<ProjectLocalizationLocale>();
        public string[] textIds = System.Array.Empty<string>();

        /// <summary>Each interpolated text's variables, keyed by text id, then variable id.</summary>
        public Dictionary<string, TextVariableTable>? textVariables;
        public string mainLocaleFileName = null!;
        public Dictionary<string, string> localeFileNames = new();
        public ProjectLocalizationFormatting formatting = new();
    }

    /// <summary>
    /// The variables a text's <c>{{neo-var:id}}</c> tokens name, keyed by
    /// variable id: one dialogue text's, or every text's of a string member.
    /// It carries what the runtime builds from them on first read.
    /// </summary>
    public sealed class TextVariableTable : Dictionary<string, TextVariable>
    {
        /// <summary>A member's parse of each of its texts, by text id.</summary>
        internal Dictionary<string, NeoTextMemo>? memos;

        /// <summary>The parse in <see cref="memos"/> that was read last.</summary>
        internal NeoTextMemo? lastMemo;

        /// <summary>
        /// The scope the joined bodies of its texts run in. They join the
        /// same expressions, and an expression binds its variables to one layout.
        /// </summary>
        internal NeoScript.NeoScriptScopeLayout? layout;
    }

    /// <summary>One <c>{{neo-var:id}}</c> token's expression, shared by every locale of its text.</summary>
    public class TextVariable
    {
        public string id = null!;
        public string sourcePath = null!;
        public string displayPath = null!;
        public string label = null!;
        public TypeInfo typeInfo = null!;
        public Pointer pointer = null!;
        public FunctionWithReturnType getter = null!;

        /// <summary>Inline source, or the reusable function's body.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? code;

        /// <summary>The reusable NeoFlow function this variable calls; null for an inline expression.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public TextVariableSourceFunction? sourceFunction;
    }

    public class TextVariableSourceFunction
    {
        public string id = null!;
        public string name = null!;
        public string returnTypeName = null!;
    }

    public class ProjectLocalizationLocale
    {
        public string locale = null!;
        public string? sourceLocale;
        public string? archivedAt;
    }

    public class ProjectLocalizationFormatting
    {
        public string syntax = "";
        public string sourceSyntax = "";
    }

    public class ProjectLocalizationLocaleFile
    {
        public int schemaVersion;
        public string projectId = null!;
        public string versionId = null!;
        public string locale = null!;
        public string? sourceLocale;
        public string formattingSyntax = "";
        public Dictionary<string, string?> values = new();
    }
}
