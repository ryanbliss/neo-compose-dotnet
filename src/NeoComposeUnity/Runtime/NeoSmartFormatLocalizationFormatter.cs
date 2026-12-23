// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
#if UNITY_7000_0_OR_NEWER
using Unity.SmartStrings;
#else
using UnityEngine.Localization.SmartFormat;
#endif

namespace NeoCompose.Runtime
{
    public sealed class NeoSmartFormatLocalizationFormatter : INeoLocalizationFormatter
    {
        private readonly SmartFormatter? formatter;
        private readonly bool defaultSyntax;
#if UNITY_7000_0_OR_NEWER
        private readonly System.Func<string, IReadOnlyDictionary<string, object?>?, string>? legacyFormat;

        [System.Obsolete("Use the constructor accepting Unity.SmartStrings.SmartFormatter.")]
        public NeoSmartFormatLocalizationFormatter(UnityEngine.Localization.SmartFormat.SmartFormatter formatter)
        {
            legacyFormat = (value, arguments) => arguments is null
                ? formatter.Format(value)
                : formatter.Format(value, arguments);
        }
#endif

        public NeoSmartFormatLocalizationFormatter()
            : this(Smart.CreateDefaultSmartFormat())
        {
            defaultSyntax = true;
        }

        public NeoSmartFormatLocalizationFormatter(SmartFormatter formatter)
        {
            this.formatter = formatter;
        }

        internal string FormatLocalized(string locale, string value, IReadOnlyDictionary<string, object?> arguments)
        {
            if (!defaultSyntax)
                return Format(value, arguments);
            return formatter!.Format(System.Globalization.CultureInfo.GetCultureInfo(locale), value, arguments);
        }

        public string Format(string value, IReadOnlyDictionary<string, object?>? arguments = null)
        {
            // A custom formatter can change delimiters. Only the default
            // grammar guarantees these argument-free strings are literals.
            if (defaultSyntax && arguments == null
                && value.IndexOf('{') < 0 && value.IndexOf('}') < 0 && value.IndexOf('\\') < 0)
                return value;
#if UNITY_7000_0_OR_NEWER
            if (legacyFormat is not null)
                return legacyFormat(value, arguments);
            // Unity 7 changed the escape character. Keep the existing doubled braces
            // for argument-free text without enabling compatibility mode for smart templates.
            if ((arguments == null || arguments.Count == 0) && (value.Contains("{{") || value.Contains("}}")))
                return string.Format(value, System.Array.Empty<object>());
#endif
            return arguments is null
                ? formatter!.Format(value)
                : formatter!.Format(value, arguments);
        }
    }
}
