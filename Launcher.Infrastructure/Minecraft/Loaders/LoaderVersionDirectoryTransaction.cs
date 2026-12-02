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

using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Minecraft;

internal static class LoaderVersionDirectoryTransaction
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>
    /// 在最终版本 JSON 中写入 Launcher 可稳定识别的原始 Minecraft 版本元数据。
    /// </summary>
    public static async Task WriteLauncherMetadataAsync(
        string gameDirectory,
        string versionName,
        string minecraftVersion,
        CancellationToken cancellationToken)
    {
        var versionJsonPath = Path.Combine(gameDirectory, "versions", versionName, $"{versionName}.json");
        JsonNode versionJson;
        await using (var jsonStream = File.OpenRead(versionJsonPath))
        {
            versionJson = await JsonNode.ParseAsync(jsonStream, cancellationToken: cancellationToken)
                ?? throw new InvalidDataException($"Version JSON is empty: {versionJsonPath}");
        }

        var versionObject = versionJson.AsObject();
        LauncherVersionMetadata.Apply(versionObject, minecraftVersion);
        await File.WriteAllTextAsync(
            versionJsonPath,
            versionObject.ToJsonString(JsonOptions),
            cancellationToken);
    }

    public static void CopyFinalVersionDirectory(
        string sourceGameDirectory,
        string destinationGameDirectory,
        string versionName,
        CancellationToken cancellationToken = default)
    {
        MinecraftVersionDirectoryCopier.CopyVersionDirectory(
            sourceGameDirectory,
            destinationGameDirectory,
            versionName,
            allowExistingDestination: true,
            cancellationToken: cancellationToken);
    }

    public static void TryDeleteDirectory(string directory, ILogger? logger = null)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (IOException exception)
        {
            logger?.LogWarning(exception, "Loader workspace cleanup failed. Directory={Directory} Stage=Cleanup", directory);
        }
        catch (UnauthorizedAccessException exception)
        {
            logger?.LogWarning(exception, "Loader workspace cleanup denied. Directory={Directory} Stage=Cleanup", directory);
        }
    }
}
