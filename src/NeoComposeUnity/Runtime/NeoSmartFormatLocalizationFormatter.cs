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
        }

        public NeoSmartFormatLocalizationFormatter(SmartFormatter formatter)
        {
            this.formatter = formatter;
        }

        public string Format(string value, IReadOnlyDictionary<string, object?>? arguments = null)
        {
#if UNITY_7000_0_OR_NEWER
            if (legacyFormat is not null)
                return legacyFormat(value, arguments);
#endif
            return arguments is null
                ? formatter!.Format(value)
                : formatter!.Format(value, arguments);
        }
    }
}
