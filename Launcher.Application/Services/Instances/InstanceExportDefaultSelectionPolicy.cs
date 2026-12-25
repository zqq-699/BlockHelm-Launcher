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

namespace Launcher.Application.Services;

/// <summary>
/// 导出文件树的默认勾选策略：采用“精细白名单 + 子项例外”。
/// 已知整合包核心目录与游戏设置默认勾选，子目录中的禁用模组、个人记录与开发缓存默认取消勾选；
/// 未识别的顶层目录与个人数据目录（如 saves、screenshots、schematics 等）默认不勾选但保留可见。
/// </summary>
public static class InstanceExportDefaultSelectionPolicy
{
    private static readonly HashSet<string> DefaultSelectedRootFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "options.txt",
        "optionsof.txt",
        "optionsshaders.txt",
        "icon.png",
        "resource_assorts.json",
        "TrashSlotSaveState.json",
        "customfov.txt",
        "paragliderSettings.nbt",
        "liteloader.properties",
        "default_reference.xml"
    };

    private static readonly HashSet<string> DefaultSelectedExactRelativeFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "CustomSkinLoader/CustomSkinLoader.json",
        "local/client_config.json",
        "local/ftbl.json",
        "local/client/sidebar_buttons.json",
        "local/client/ftbutilities.cfg",
        "local/client/ftblib.cfg",
        "local/client/xencraft.cfg"
    };

    private static readonly HashSet<string> ModDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "mods",
        "coremods",
        "lib",
        "plugins"
    };

    private static readonly HashSet<string> AlwaysDefaultSelectedRootDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        // 配置与默认配置
        "defaultconfigs",
        "configureddefaults",

        // 资源包、光影包与数据包
        "resourcepacks",
        "texturepacks",
        "shaderpacks",
        "datapacks",

        // 常见整合包脚本与资源目录
        "scripts",
        "openloader",
        "global_packs",
        "global_resource_packs",
        "global_data_packs",
        "optional_data_packs",
        "moonlight-global-datapacks",
        "patchouli_books",
        "resources",
        "oresources",
        "packmenu",
        "fontfiles",
        "mods-resourcepacks",
        "resource_assorts",
        "structures",
        "maps",
        "addons",
        "multiblocked",
        "modpack-update-checker",
        "worldshape",
        "matmos",
        "craftpresence",
        "pointblanks",
        "tacz",
        "immersive_paintings",
        "hotai",
        "bansoukou",
        "gg.essential.mod"
    };

    public static bool ShouldSelectByDefault(string relativePath, bool isDirectory)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return false;

        var normalized = relativePath.Replace('\\', '/').Trim('/');
        if (normalized.Length == 0)
            return false;

        var slashIndex = normalized.IndexOf('/');
        if (slashIndex < 0)
        {
            if (!isDirectory)
                return DefaultSelectedRootFiles.Contains(normalized);

            return AlwaysDefaultSelectedRootDirectories.Contains(normalized)
                || ModDirectories.Contains(normalized)
                || normalized.Equals("config", StringComparison.OrdinalIgnoreCase)
                || normalized.Equals("essential", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("kubejs", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("template", StringComparison.OrdinalIgnoreCase);
        }

        var topSegment = normalized[..slashIndex];
        var remainder = normalized[(slashIndex + 1)..];

        if (!isDirectory && DefaultSelectedExactRelativeFiles.Contains(normalized))
            return true;

        if (AlwaysDefaultSelectedRootDirectories.Contains(topSegment))
            return true;

        if (ModDirectories.Contains(topSegment))
            return ShouldSelectModEntry(remainder, isDirectory);

        if (topSegment.Equals("config", StringComparison.OrdinalIgnoreCase))
            return ShouldSelectConfigEntry(remainder, isDirectory);

        if (topSegment.Equals("essential", StringComparison.OrdinalIgnoreCase))
            return ShouldSelectEssentialEntry(remainder, isDirectory);

        if (topSegment.Equals("journeymap", StringComparison.OrdinalIgnoreCase))
            return IsUnderSubdirectory(remainder, "config") || IsUnderSubdirectory(remainder, "server");

        if (topSegment.StartsWith("kubejs", StringComparison.OrdinalIgnoreCase))
            return ShouldSelectKubeJsEntry(remainder, isDirectory);

        if (topSegment.StartsWith("template", StringComparison.OrdinalIgnoreCase))
            return !IsUnderSubdirectory(remainder, "playerdata") && !IsUnderSubdirectory(remainder, "stats");

        return false;
    }

    private static bool ShouldSelectModEntry(string remainder, bool isDirectory)
    {
        if (isDirectory)
            return true;

        return !remainder.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
            && !remainder.EndsWith(".old", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ShouldSelectConfigEntry(string remainder, bool isDirectory)
    {
        if (IsUnderSubdirectory(remainder, "jei/world"))
            return false;

        if (IsUnderSubdirectory(remainder, "worldedit"))
            return !isDirectory && remainder.Equals("worldedit/worldedit.properties", StringComparison.OrdinalIgnoreCase);

        if (IsUnderSubdirectory(remainder, "spark"))
            return !isDirectory && remainder.Equals("spark/config.json", StringComparison.OrdinalIgnoreCase);

        return true;
    }

    private static bool ShouldSelectEssentialEntry(string remainder, bool isDirectory)
    {
        if (isDirectory || remainder.Contains('/', StringComparison.Ordinal))
            return false;

        return remainder.IndexOf(".jar", StringComparison.OrdinalIgnoreCase) < 0;
    }

    private static bool ShouldSelectKubeJsEntry(string remainder, bool isDirectory)
    {
        if (IsUnderSubdirectory(remainder, "probe") || IsUnderSubdirectory(remainder, "exported"))
            return false;

        if (!isDirectory
            && (remainder.Equals("jsconfig.json", StringComparison.OrdinalIgnoreCase)
                || remainder.Equals("README.txt", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return true;
    }

    private static bool IsUnderSubdirectory(string remainder, string prefix) =>
        remainder.Equals(prefix, StringComparison.OrdinalIgnoreCase)
        || (remainder.Length > prefix.Length
            && remainder[prefix.Length] == '/'
            && remainder.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
}
