/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, version 3.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program. If not, see <https://www.gnu.org/licenses/>.
 *
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Globalization;
using System.Windows.Markup;
using System.Windows.Media;
using Launcher.Domain.Models;

namespace Launcher.App.Services;

public sealed class SystemLauncherFontCatalog : ILauncherFontCatalog
{
    private static readonly XmlLanguage EnUsLanguage = XmlLanguage.GetLanguage("en-US");

    private static readonly HashSet<string> ExcludedFontFamilies = new(StringComparer.OrdinalIgnoreCase)
    {
        "HoloLens MDL2 Assets",
        "Marlett",
        "MT Extra",
        "Segoe Fluent Icons",
        "Segoe MDL2 Assets",
        "Segoe UI Emoji",
        "Segoe UI Historic",
        "Segoe UI Symbol",
        "Symbol",
        "Webdings",
        "Wingdings",
        "Wingdings 2",
        "Wingdings 3"
    };

    public IReadOnlyList<LauncherFontDescriptor> GetAvailableFonts()
    {
        var currentLanguages = BuildPreferredLanguages(CultureInfo.CurrentUICulture);
        var byId = new Dictionary<string, LauncherFontDescriptor>(StringComparer.OrdinalIgnoreCase);

        foreach (var fontFamily in Fonts.SystemFontFamilies)
        {
            var rawId = ResolveInvariantName(fontFamily);
            var id = LauncherFontFamilies.Normalize(rawId);
            if (string.IsNullOrEmpty(id) || IsExcluded(id, fontFamily))
                continue;

            var displayName = ResolveDisplayName(fontFamily, currentLanguages, id);
            byId.TryAdd(id, new LauncherFontDescriptor(id, displayName));
        }

        return byId.Values
            .OrderBy(item => item.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string ResolveInvariantName(FontFamily fontFamily)
    {
        if (fontFamily.FamilyNames.TryGetValue(EnUsLanguage, out var enName)
            && !string.IsNullOrWhiteSpace(enName))
        {
            return enName;
        }

        return fontFamily.Source;
    }

    private static string ResolveDisplayName(
        FontFamily fontFamily,
        IReadOnlyList<XmlLanguage> preferredLanguages,
        string fallbackName)
    {
        foreach (var language in preferredLanguages)
        {
            if (fontFamily.FamilyNames.TryGetValue(language, out var localizedName)
                && !string.IsNullOrWhiteSpace(localizedName))
            {
                return localizedName.Trim();
            }
        }

        return fallbackName;
    }

    private static IReadOnlyList<XmlLanguage> BuildPreferredLanguages(CultureInfo culture)
    {
        var languages = new List<XmlLanguage>();
        var current = culture;
        while (!string.IsNullOrEmpty(current.Name))
        {
            TryAddLanguage(languages, current.IetfLanguageTag);
            if (string.Equals(current.Name, "zh-Hans", StringComparison.OrdinalIgnoreCase))
                TryAddLanguage(languages, "zh-CN");
            else if (string.Equals(current.Name, "zh-Hant", StringComparison.OrdinalIgnoreCase))
            {
                TryAddLanguage(languages, "zh-TW");
                TryAddLanguage(languages, "zh-HK");
            }

            if (current.Parent.Equals(current))
                break;
            current = current.Parent;
        }

        return languages;
    }

    private static void TryAddLanguage(ICollection<XmlLanguage> languages, string tag)
    {
        try
        {
            var language = XmlLanguage.GetLanguage(tag);
            if (!languages.Contains(language))
                languages.Add(language);
        }
        catch (ArgumentException)
        {
        }
    }

    private static bool IsExcluded(string id, FontFamily fontFamily)
    {
        if (ExcludedFontFamilies.Contains(id)
            || id.StartsWith("Global ", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            foreach (var typeface in fontFamily.GetTypefaces())
            {
                if (typeface.TryGetGlyphTypeface(out var glyphTypeface))
                    return glyphTypeface.Symbol;
            }
        }
        catch
        {
            return true;
        }

        return false;
    }
}
