// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Globalization;
using System.Text;

namespace NeoCompose.Runtime
{
    /// <summary>
    /// A string spelled exactly as the web's <c>JSON.stringify</c> spells it,
    /// for text both runtimes hash. Newtonsoft escapes U+2028, U+2029 and, under
    /// a host's <c>EscapeNonAscii</c>, every non-ASCII character, so its
    /// spelling is not parity.
    /// </summary>
    internal static class NeoJsonString
    {
        /// <summary>
        /// Quotes <paramref name="value"/>, escaping only what <c>JSON.stringify</c>
        /// escapes: the quote, the backslash, control characters (with
        /// <c>\b</c>, <c>\f</c>, <c>\n</c>, <c>\r</c> and <c>\t</c> short
        /// forms) and a lone surrogate, as lowercase <c>\uXXXX</c>.
        /// </summary>
        internal static string Quote(string value)
        {
            StringBuilder? builder = null;
            int copied = 0;
            for (int index = 0; index < value.Length; index++)
            {
                char c = value[index];
                string? escape = c switch
                {
                    '"' => "\\\"",
                    '\\' => "\\\\",
                    '\b' => "\\b",
                    '\f' => "\\f",
                    '\n' => "\\n",
                    '\r' => "\\r",
                    '\t' => "\\t",
                    _ => null,
                };
                if (escape is null)
                {
                    if (char.IsHighSurrogate(c) && index + 1 < value.Length && char.IsLowSurrogate(value[index + 1]))
                    {
                        index++;
                        continue;
                    }
                    if (c >= ' ' && !char.IsSurrogate(c))
                        continue;
                    escape = "\\u" + ((int)c).ToString("x4", CultureInfo.InvariantCulture);
                }
                builder ??= new StringBuilder(value.Length + 8).Append('"');
                builder.Append(value, copied, index - copied).Append(escape);
                copied = index + 1;
            }
            if (builder is null)
                return string.Concat("\"", value, "\"");
            return builder.Append(value, copied, value.Length - copied).Append('"').ToString();
        }
    }
}
