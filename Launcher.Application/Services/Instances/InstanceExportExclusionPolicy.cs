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
/// 统一判定实例目录中不应展示在导出文件树里、也禁止被导出的运行时、缓存、启动器元数据与账号凭据路径。
/// </summary>
public static class InstanceExportExclusionPolicy
{
    private static readonly HashSet<string> ExcludedRootDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        // 游戏原生库与共享 .minecraft 根结构
        "natives",
        "native",
        "$native",
        "$natives",
        "versions",
        "assets",
        "libraries",
        "jars",

        // 日志与崩溃报告
        "logs",
        "crash-reports",

        // BlockHelm 与其他启动器目录
        "BHL",
        "PCL",
        ".hmcl",
        ".axolotl",
        ".theseus",
        ".curseclient",
        "webcache2",
        "modrinth_logs",
        "launcher_logs",

        // 加载器与运行期内部缓存
        ".fabric",
        ".quilt",
        ".mixin.out",
        ".optifine",
        ".cache",
        "cache",
        "downloads",
        "debug",
        "asm",
        "structureCacheV1",
        "avatar-cache",
        "cosmetic-cache",
        "server-resource-packs",
        ".replay_cache",
        ".bobby",
        ".voxy",

        // 显卡驱动缓存目录
        "NVIDIA",
        "AMD"
    };

    private static readonly HashSet<string> ExcludedAnyLevelDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        "__MACOSX"
    };

    private static readonly HashSet<string> ExcludedRelativeDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        // 账号与登录凭据 Mod 目录
        "config/accountsx",
        "config/ias",
        "config/authme",
        "config/oauth",
        "config/accountswitcher",

        // Mod 内部运行期缓存子目录
        "mods/.connector",
        "mods/mcef-libraries",
        "mods/mcef-cache",
        "CustomSkinLoader/caches",
        ".sable/natives",
        "local/crash_assistant",
        "config/super_resolution/libraries",
        "config/Veinminer/update",
        "config/epicfight/native"
    };

    private static readonly HashSet<string> ExcludedRootFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        // 启动器元数据与配置
        "PCL.ini",
        "clientId.txt",
        "hmclversion.cfg",
        "modpack.cfg",
        "pack.json",
        "launcher.jar",
        "instance-game-settings.json",
        "sjmclcfg.json",
        "install_profile.json",
        "profile.json",
        "manifest.json",
        "minecraftinstance.json",
        "modrinth.index.json",
        "launcher_settings.json",
        "launcher_ui_state.json",
        "launcher_cef_log.txt",
        "launcher_log.txt",
        "launcher.pack.lzma",
        "treatment_tags.json",
        "log4j2.xml",
        "irisUpdateInfo.json"
    };

    private static readonly HashSet<string> ExcludedRelativeFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        // 账号与登录凭据 Mod 配置/令牌文件
        "config/reauth.cfg",
        "config/reauth.toml",
        "config/reauth.json",
        "config/authme.json",
        "config/authme.json5",
        "config/authme.toml",
        "config/oauth.json",
        "config/oauth.json5",
        "config/oauth.toml",
        "essential/tokens.json",
        "essential/screenshot-checksum-caches.json"
    };

    private static readonly HashSet<string> ExcludedAnyLevelSensitiveOrJunkFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        // 账号、令牌与用户隐私缓存（任意层级一律禁止）
        "launcher_accounts.json",
        "launcher_msa_credentials.bin",
        "launcher_profiles.json",
        "accounts.json",
        "account-state.json",
        "credentials.json",
        "realms_persistence.json",
        "usercache.json",
        "usernamecache.json",
        "ias.json",
        ".env",

        // 操作系统垃圾文件
        ".DS_Store",
        "desktop.ini",
        "Thumbs.db"
    };

    public static bool ShouldExclude(
        string relativePath,
        string name,
        bool isDirectory,
        IReadOnlySet<string>? excludedRootVersionStems = null)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || string.IsNullOrWhiteSpace(name))
            return true;

        var normalizedRelativePath = relativePath.Replace('\\', '/').Trim('/');
        var isTopLevel = !normalizedRelativePath.Contains('/', StringComparison.Ordinal);

        if (isDirectory)
            return ShouldExcludeDirectory(normalizedRelativePath, name, isTopLevel);

        return ShouldExcludeFile(normalizedRelativePath, name, isTopLevel, excludedRootVersionStems);
    }

    private static bool ShouldExcludeDirectory(string normalizedRelativePath, string name, bool isTopLevel)
    {
        if (ExcludedAnyLevelDirectories.Contains(name))
            return true;

        if (ExcludedRelativeDirectories.Contains(normalizedRelativePath))
            return true;

        if (!isTopLevel)
            return false;

        if (ExcludedRootDirectories.Contains(name))
            return true;

        return name.EndsWith("-natives", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("natives-", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ShouldExcludeFile(
        string normalizedRelativePath,
        string name,
        bool isTopLevel,
        IReadOnlySet<string>? excludedRootVersionStems)
    {
        if (ExcludedAnyLevelSensitiveOrJunkFiles.Contains(name))
            return true;

        if (ExcludedRelativeFiles.Contains(normalizedRelativePath))
            return true;

        // 凭据类前缀/模式与常见临时/系统/日志后缀（任意层级）
        if (name.StartsWith("microsoft_accounts.json", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("launcher_accounts", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(".DS_Store", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("._", StringComparison.Ordinal)
            || (name.StartsWith(".axolotl-export-", StringComparison.OrdinalIgnoreCase)
                && name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            || name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".log.gz", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".dat_old", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".BakaCoreInfo", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".pw.toml", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".pem", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".p12", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!isTopLevel)
            return false;

        if (ExcludedRootFiles.Contains(name))
            return true;

        if (excludedRootVersionStems is { Count: > 0 } && IsExcludedRootVersionArtifact(name, excludedRootVersionStems))
            return true;

        return false;
    }

    private static bool IsExcludedRootVersionArtifact(string fileName, IReadOnlySet<string> stems)
    {
        ReadOnlySpan<char> span = fileName;
        if (span.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
            span = span[..^4];
        else if (span.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            span = span[..^5];
        else
            return false;

        return span.Length > 0 && stems.Contains(span.ToString());
    }
}
