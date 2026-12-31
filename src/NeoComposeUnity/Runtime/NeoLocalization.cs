// Copyright (c) Ryan Bliss and contributors. All rights reserved.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using NeoCompose.Runtime.Json;
using UnityEngine;

namespace NeoCompose.Runtime
{
    public sealed class NeoLocalization
    {
        private readonly ProjectLocalizationExport? export;
        private readonly INeoLocalizationLocaleFileSource? source;
        private readonly INeoLocalizationFormatter formatter;
        private readonly bool useStreamingAssetsForNonMainLocales;
        private readonly string streamingAssetsRelativePath;
        private readonly Dictionary<string, ProjectLocalizationLocale> localeConfigByLocale = new(System.StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ProjectLocalizationLocaleFile> loadedLocales = new(System.StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Task<bool>> loadingLocales = new(System.StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> warnedMissingTextIds = new();
        private string[]? fallbackChain;
        private string? fallbackChainLocale;

        public string MainLocale
        {
            get;
        }
        public string CurrentLocale
        {
            get; private set;
        }
        public IReadOnlyList<string> SupportedLocales
        {
            get;
        }
        public IReadOnlyCollection<string> LoadedLocales => loadedLocales.Keys;

        // Tuple set keys use resolved text and must refresh after locale data changes.
        // Unique across instances, so a member that clients share can key on it alone.
        internal long Revision
        {
            get; private set;
        } = NextRevision();

        internal event System.Action? RevisionChanged;

        private static long lastRevision;

        private static long NextRevision() => System.Threading.Interlocked.Increment(ref lastRevision);

        private NeoLocalization(
            ProjectLocalizationExport? export,
            INeoLocalizationLocaleFileSource? source = null,
            NeoLocalizationOptions? options = null,
            INeoLocalizationFormatter? formatter = null)
        {
            this.export = export;
            this.source = source;
            this.formatter = formatter ?? new NeoSmartFormatLocalizationFormatter();
            useStreamingAssetsForNonMainLocales = options?.useStreamingAssetsForNonMainLocales == true;
            streamingAssetsRelativePath =
                options?.streamingAssetsRelativePath ?? NeoComposeDefaults.LocalizationStreamingAssetsRelativePath;
            MainLocale = export?.mainLocale ?? "en-US";
            var supported = new List<string>();
            foreach (var locale in export?.supportedLocales ?? System.Array.Empty<ProjectLocalizationLocale>())
            {
                if (string.IsNullOrEmpty(locale.locale))
                    continue;
                if (!string.IsNullOrEmpty(locale.archivedAt))
                    continue;
                if (localeConfigByLocale.TryAdd(locale.locale, locale))
                    supported.Add(locale.locale);
            }
            SupportedLocales = supported.ToArray();
            CurrentLocale = ResolveInitialLocale(options);
        }

        public static NeoLocalization CreateEmpty(ProjectLocalizationExport? export)
        {
            return new NeoLocalization(export);
        }

        public static NeoLocalization LoadMain(
            ProjectLocalizationExport? export,
            INeoLocalizationLocaleFileSource source,
            NeoLocalizationOptions? options = null)
        {
            var localization = new NeoLocalization(export, source, options);
            if (export == null || string.IsNullOrEmpty(export.mainLocale))
            {
                return localization;
            }

            if (source.TryLoadResourcesLocale(export, export.mainLocale, out var mainFile) && Matches(export.mainLocale, mainFile))
            {
                localization.loadedLocales[export.mainLocale] = mainFile!;
            }

            return localization;
        }

        public void SetLocale(string locale)
        {
            string resolved = ResolveSupportedLocale(locale);
            if (CurrentLocale == resolved)
                return;
            CurrentLocale = resolved;
            Revision = NextRevision();
            RevisionChanged?.Invoke();
        }

        public bool LoadLocale(string locale)
        {
            var resolved = ResolveSupportedLocale(locale);
            return LoadLocaleIfAvailable(resolved) != null;
        }

        public async Task<bool> LoadLocaleAsync(string locale)
        {
            var resolved = ResolveSupportedLocale(locale);
            if (loadedLocales.ContainsKey(resolved))
                return true;
            if (export == null || source == null)
                return false;

            if (!useStreamingAssetsForNonMainLocales ||
                string.Equals(resolved, MainLocale, System.StringComparison.OrdinalIgnoreCase))
            {
                return LoadLocale(resolved);
            }

            if (loadingLocales.TryGetValue(resolved, out var active))
                return await active;
            var load = LoadStreamingLocaleAsync(resolved);
            loadingLocales.Add(resolved, load);
            try
            {
                return await load;
            }
            finally
            {
                loadingLocales.Remove(resolved);
            }
        }

        private async Task<bool> LoadStreamingLocaleAsync(string locale)
        {
            var file = await source!.LoadStreamingAssetsLocaleAsync(export!, locale, streamingAssetsRelativePath);
            return Matches(locale, file) && TryAddLoadedLocale(file);
        }

        private static bool Matches(string locale, ProjectLocalizationLocaleFile? file) =>
            file?.values != null && string.Equals(file.locale, locale, System.StringComparison.OrdinalIgnoreCase);

        public async Task LoadAsync()
        {
            foreach (var locale in CurrentFallbackChain())
            {
                await LoadLocaleAsync(locale);
            }
        }

        public string ResolveText(
            string? textId,
            IReadOnlyDictionary<string, object?>? arguments = null)
        {
            if (TryResolveTextTemplate(textId, out var template, out var locale))
            {
                return FormatResolvedText(template, arguments, locale);
            }
            return textId ?? "";
        }

        public bool TryResolveText(
            string? textId,
            out string value,
            IReadOnlyDictionary<string, object?>? arguments = null)
        {
            if (TryResolveTextTemplate(textId, out var template, out var locale))
            {
                value = FormatResolvedText(template, arguments, locale);
                return true;
            }
            value = textId ?? "";
            return false;
        }

        /// <summary>Parsed dialogue texts with variables, by text id.</summary>
        internal Dictionary<string, NeoTextTemplate> TextTemplates { get; } = new();

        /// <summary>The variables a text's <c>{{neo-var:id}}</c> tokens interpolate, or null when it has none.</summary>
        internal TextVariableTable? TextVariables(string textId)
        {
            if (export?.textVariables == null)
                return null;
            return export.textVariables.TryGetValue(textId, out var variables) ? variables : null;
        }

        /// <summary>Texts whose variables are being read, innermost last, with the <c>this</c> each reads.</summary>
        internal NeoOpenTexts InterpolatingTexts { get; } = new();

        public string ResolveTextTemplate(string? textId)
        {
            return TryResolveTextTemplate(textId, out var value)
                ? value
                : textId ?? "";
        }

        public bool TryResolveTextTemplate(string? textId, out string value) =>
            TryResolveTextTemplate(textId, out value, out _);

        private bool TryResolveTextTemplate(string? textId, out string value, out string locale)
        {
            locale = CurrentLocale;
            value = textId ?? "";
            if (string.IsNullOrEmpty(textId))
                return false;

            string[] chain = CurrentFallbackChain();
            for (int i = 0; i < chain.Length; i++)
            {
                var localeFile = LoadLocaleIfAvailable(chain[i]);
                if (localeFile == null)
                    continue;
                if (!localeFile.values.TryGetValue(textId, out var candidate))
                    continue;
                if (candidate == null)
                    continue;

                locale = chain[i];
                value = candidate;
                return true;
            }

            if (warnedMissingTextIds.Add(textId))
            {
                Debug.LogWarning($"Neo Compose localized text id '{textId}' was not found.");
            }
            return false;
        }

        public string FormatResolvedText(
            string template,
            IReadOnlyDictionary<string, object?>? arguments = null)
            => FormatResolvedText(template, arguments, CurrentLocale);

        private string FormatResolvedText(string template, IReadOnlyDictionary<string, object?>? arguments, string locale)
        {
            int start = arguments == null ? 0 : NeoTextArguments.ReadDeclarations(template);
            return FormatText("<resolved>", locale, template.Substring(start), arguments, start > 0);
        }

        internal bool TryAddLoadedLocale(ProjectLocalizationLocaleFile? file)
        {
            if (file == null || string.IsNullOrEmpty(file.locale))
                return false;
            loadedLocales[file.locale] = file;
            Revision = NextRevision();
            RevisionChanged?.Invoke();
            return true;
        }

        private string ResolveInitialLocale(NeoLocalizationOptions? options)
        {
            if (!string.IsNullOrEmpty(options?.localeOverride))
            {
                return ResolveSupportedLocale(options.localeOverride!);
            }

            if (options?.preloadSystemLocale != false)
            {
                var systemLocale = CultureInfo.CurrentUICulture.Name;
                if (!string.IsNullOrEmpty(systemLocale))
                {
                    return ResolveSupportedLocale(systemLocale);
                }
            }

            return ResolveSupportedLocale(MainLocale);
        }

        private string ResolveSupportedLocale(string locale)
        {
            if (SupportedLocales.Count == 0)
                return MainLocale;
            // Platform locale names can use underscores for region or script.
            locale = locale.Replace('_', '-');
            System.ReadOnlySpan<char> language = LocaleLanguage(locale);
            string? languageMatch = null;
            string? fallback = null;
            for (int i = 0; i < SupportedLocales.Count; i++)
            {
                var candidate = SupportedLocales[i];
                if (string.Equals(candidate.Replace('_', '-'), locale, System.StringComparison.OrdinalIgnoreCase))
                    return candidate;
                if (languageMatch is null && !language.IsEmpty && System.MemoryExtensions.Equals(LocaleLanguage(candidate), language, System.StringComparison.OrdinalIgnoreCase))
                    languageMatch = candidate;
                if (fallback is null && string.Equals(candidate, MainLocale, System.StringComparison.OrdinalIgnoreCase))
                    fallback = candidate;
            }
            return languageMatch ?? fallback ?? MainLocale;
        }

        private static System.ReadOnlySpan<char> LocaleLanguage(string locale)
        {
            for (int i = 0; i < locale.Length; i++)
                if (locale[i] is '-' or '_')
                    return System.MemoryExtensions.AsSpan(locale, 0, i);
            return locale;
        }

        // The chain depends only on the current locale, so reads reuse one array.
        private string[] CurrentFallbackChain()
        {
            if (fallbackChain is null || !ReferenceEquals(fallbackChainLocale, CurrentLocale))
            {
                fallbackChain = new List<string>(BuildLocaleFallbackChain(CurrentLocale)).ToArray();
                fallbackChainLocale = CurrentLocale;
            }
            return fallbackChain;
        }

        private IEnumerable<string> BuildLocaleFallbackChain(string locale)
        {
            var seen = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
            var current = ResolveSupportedLocale(locale);
            while (!string.IsNullOrEmpty(current) && seen.Add(current))
            {
                yield return current;
                if (!localeConfigByLocale.TryGetValue(current, out var config))
                    break;
                current = string.IsNullOrEmpty(config.sourceLocale) ? MainLocale : ResolveSupportedLocale(config.sourceLocale!);
            }

            if (!string.IsNullOrEmpty(MainLocale) && seen.Add(MainLocale))
            {
                yield return MainLocale;
            }
        }

        private ProjectLocalizationLocaleFile? LoadLocaleIfAvailable(string locale)
        {
            if (loadedLocales.TryGetValue(locale, out var cached))
                return cached;
            if (export == null || source == null)
                return null;
            if (useStreamingAssetsForNonMainLocales &&
                !string.Equals(locale, MainLocale, System.StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (!source.TryLoadResourcesLocale(export, locale, out var file))
            {
                return null;
            }

            return Matches(locale, file) && TryAddLoadedLocale(file) ? file : null;
        }

        internal string FormatNamedText(string? textId, string template, IReadOnlyDictionary<string, object?> arguments)
        {
            // SmartFormat plural branches are positional. A fallback text
            // needs the culture the exporter used to order those branches.
            TryResolveTextTemplate(textId, out _, out var locale);
            return FormatText(textId ?? "<resolved>", locale, template, arguments, true);
        }

        private string FormatText(
            string textId,
            string locale,
            string template,
            IReadOnlyDictionary<string, object?>? arguments, bool localized)
        {
            try
            {
                if (localized && arguments != null && formatter is NeoSmartFormatLocalizationFormatter smart)
                    return smart.FormatLocalized(locale, template, arguments);
                return formatter.Format(template, arguments);
            }
            catch (System.Exception ex)
            {
                string message = $"Neo Compose localized text id '{textId}' for locale '{locale}' could not be formatted: {ex.Message}";
                Debug.LogWarning(message);
                return template;
            }
        }
    }
}
