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

namespace Launcher.Domain.Models;

public static class LauncherFontFamilies
{
    public const string Default = "";
    public const string FallbackFontFamilyName = "Microsoft YaHei UI";
    private const int MaxLength = 128;

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return Default;

        var trimmed = value.Trim();
        if (trimmed.Length > MaxLength)
            return Default;

        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch) || ch is ',' or ';' or '#')
                return Default;
        }

        return trimmed;
    }

    public static bool IsDefault(string? value) =>
        string.IsNullOrEmpty(Normalize(value));

    public static string ResolveEffectiveFontFamilySource(string? value)
    {
        var normalized = Normalize(value);
        if (string.IsNullOrEmpty(normalized)
            || string.Equals(normalized, FallbackFontFamilyName, StringComparison.OrdinalIgnoreCase))
        {
            return FallbackFontFamilyName;
        }

        return $"{normalized}, {FallbackFontFamilyName}";
    }
}
