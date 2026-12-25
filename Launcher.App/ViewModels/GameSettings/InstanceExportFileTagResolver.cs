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

using Launcher.App.Resources;
using Launcher.Application.Services;

namespace Launcher.App.ViewModels.GameSettings;

/// <summary>
/// 为实例根目录中的常见通用文件夹和文件解析本地化标签。
/// </summary>
internal static class InstanceExportFileTagResolver
{
    public static string? Resolve(InstanceFileTreeEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrWhiteSpace(entry.RelativePath)
            || entry.RelativePath.Contains('/', StringComparison.Ordinal))
        {
            return null;
        }

        return entry.IsDirectory
            ? ResolveDirectoryTag(entry.Name)
            : ResolveFileTag(entry.Name);
    }

    private static string? ResolveDirectoryTag(string name)
    {
        if (name.Equals("mods", StringComparison.OrdinalIgnoreCase))
            return Strings.GameSettings_ExportTagMods;
        if (name.Equals("resourcepacks", StringComparison.OrdinalIgnoreCase))
            return Strings.GameSettings_ExportTagResourcePacks;
        if (name.Equals("shaderpacks", StringComparison.OrdinalIgnoreCase))
            return Strings.GameSettings_ExportTagShaderPacks;
        if (name.Equals("saves", StringComparison.OrdinalIgnoreCase))
            return Strings.GameSettings_ExportTagSaves;
        if (name.Equals("datapacks", StringComparison.OrdinalIgnoreCase))
            return Strings.GameSettings_ExportTagDataPacks;
        if (name.Equals("texturepacks", StringComparison.OrdinalIgnoreCase))
            return Strings.GameSettings_ExportTagTexturePacks;
        if (name.Equals("config", StringComparison.OrdinalIgnoreCase))
            return Strings.GameSettings_ExportTagConfig;
        if (name.Equals("defaultconfigs", StringComparison.OrdinalIgnoreCase))
            return Strings.GameSettings_ExportTagDefaultConfigs;
        if (name.Equals("screenshots", StringComparison.OrdinalIgnoreCase))
            return Strings.GameSettings_ExportTagScreenshots;
        if (name.Equals("logs", StringComparison.OrdinalIgnoreCase))
            return Strings.GameSettings_ExportTagLogs;
        if (name.Equals("crash-reports", StringComparison.OrdinalIgnoreCase))
            return Strings.GameSettings_ExportTagCrashReports;
        if (name.Equals("schematics", StringComparison.OrdinalIgnoreCase))
            return Strings.GameSettings_ExportTagSchematics;
        if (name.Equals("kubejs", StringComparison.OrdinalIgnoreCase))
            return Strings.GameSettings_ExportTagKubeJs;
        if (name.Equals("scripts", StringComparison.OrdinalIgnoreCase))
            return Strings.GameSettings_ExportTagScripts;
        if (name.Equals("natives", StringComparison.OrdinalIgnoreCase))
            return Strings.GameSettings_ExportTagNatives;
        if (name.Equals("BHL", StringComparison.OrdinalIgnoreCase))
            return Strings.GameSettings_ExportTagLauncherConfig;

        return null;
    }

    private static string? ResolveFileTag(string name)
    {
        if (name.Equals("options.txt", StringComparison.OrdinalIgnoreCase))
            return Strings.GameSettings_ExportTagOptions;
        if (name.Equals("optionsof.txt", StringComparison.OrdinalIgnoreCase))
            return Strings.GameSettings_ExportTagOptiFineOptions;
        if (name.Equals("optionsshaders.txt", StringComparison.OrdinalIgnoreCase))
            return Strings.GameSettings_ExportTagShaderOptions;
        if (name.Equals("servers.dat", StringComparison.OrdinalIgnoreCase))
            return Strings.GameSettings_ExportTagServers;

        return null;
    }
}
