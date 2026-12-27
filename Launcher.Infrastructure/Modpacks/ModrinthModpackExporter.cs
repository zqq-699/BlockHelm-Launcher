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

using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Launcher.Application.Services;
using Launcher.Domain.Models;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Modpacks;

/// <summary>
/// 把实例文件解析为 Modrinth mrpack 清单，并将无法映射的文件安全写入 overrides。
/// </summary>
internal sealed class ModrinthModpackExporter
{
    private const int HashBatchSize = 100;
    private const double HashStartPercent = 12;
    private const double HashEndPercent = 38;
    private const double ResolveStartPercent = 38;
    private const double ResolveEndPercent = 55;
    private static readonly TimeSpan ProgressReportInterval = TimeSpan.FromMilliseconds(50);

    // 可由 Modrinth 识别的文件写入 downloads 清单，其余本地内容作为 override 保证导出完整性。
    private readonly ModpackExportCandidateCollector candidateCollector;
    private readonly ModpackExportArchiveWriter archiveWriter;
    private readonly ModrinthApiClient apiClient;
    private readonly ILogger logger;

    public ModrinthModpackExporter(
        ModpackExportCandidateCollector candidateCollector,
        ModpackExportArchiveWriter archiveWriter,
        ModrinthApiClient apiClient,
        ILogger logger)
    {
        this.candidateCollector = candidateCollector;
        this.archiveWriter = archiveWriter;
        this.apiClient = apiClient;
        this.logger = logger;
    }

    public async Task<ModpackExportResult> ExportAsync(
        ModpackExportRequest request,
        IProgress<LauncherProgress>? progress,
        CancellationToken cancellationToken)
    {
        // 先冻结候选与哈希，再创建目标压缩包；任何失败都清理未完成输出。
        logger.LogInformation(
            "Modrinth modpack export started. InstanceDirectory={InstanceDirectory} SelectedPathCount={SelectedPathCount} BundleAllFilesLocally={BundleAllFilesLocally} IncludeMods={IncludeMods} IncludeDisabledMods={IncludeDisabledMods} IncludeResourcePacks={IncludeResourcePacks} IncludeShaderPacks={IncludeShaderPacks} IncludeConfig={IncludeConfig}",
            request.Instance.InstanceDirectory,
            request.SelectedRelativePaths?.Count,
            request.BundleAllFilesLocally,
            request.IncludeMods,
            request.IncludeDisabledMods,
            request.IncludeResourcePacks,
            request.IncludeShaderPacks,
            request.IncludeConfig);

        try
        {
            // 清单和 overrides 写入同一 ZipArchive 会话，关闭归档后才报告成功。
            var collected = await candidateCollector
                .CollectAsync(request, progress, cancellationToken)
                .ConfigureAwait(false);
            var candidates = collected.Candidates;
            if (request.SelectedRelativePaths is not null && candidates.Count == 0)
            {
                return new ModpackExportResult(
                    false,
                    ModpackExportFailureReason.NoSelectedFiles,
                    SkippedMissingFileCount: collected.SkippedMissingFileCount);
            }

            var (resolvedCandidates, hashMissingCount) = await CreateCandidatesAsync(candidates, progress, cancellationToken)
                .ConfigureAwait(false);
            var matches = await ResolveMatchesAsync(resolvedCandidates, progress, cancellationToken)
                .ConfigureAwait(false);

            var manifestFiles = new List<ModrinthManifestFile>();
            var manifestFileKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var overrideFiles = new List<ModpackExportArchiveFile>();
            foreach (var candidate in resolvedCandidates)
            {
                if (!candidate.IsOverrideOnly
                    && candidate.Sha1 is { } sha1
                    && matches.TryGetValue(sha1, out var match)
                    && !string.IsNullOrWhiteSpace(match.Url)
                    && manifestFileKeys.Add(candidate.OverridePath))
                {
                    manifestFiles.Add(new ModrinthManifestFile(
                        candidate.OverridePath,
                        new ModrinthManifestHashes(
                            candidate.Sha1,
                            string.IsNullOrWhiteSpace(candidate.Sha512) ? match.Sha512 : candidate.Sha512),
                        Environment: null,
                        [match.Url],
                        candidate.SizeBytes ?? match.Size));
                    continue;
                }

                overrideFiles.Add(new ModpackExportArchiveFile(candidate.SourcePath, candidate.OverridePath));
            }

            if (request.SelectedRelativePaths is null && request.IncludeConfig)
                overrideFiles.AddRange(ModpackExportCandidateCollector.CollectConfigFiles(request.Instance.InstanceDirectory));

            if (request.SelectedRelativePaths is not null && manifestFiles.Count == 0 && overrideFiles.Count == 0)
            {
                return new ModpackExportResult(
                    false,
                    ModpackExportFailureReason.NoSelectedFiles,
                    SkippedMissingFileCount: collected.SkippedMissingFileCount + hashMissingCount);
            }

            var writeResult = await archiveWriter.WriteAsync(
                    request.OutputArchivePath,
                    "modrinth.index.json",
                    CreateManifest(request, manifestFiles),
                    overrideFiles,
                    progress,
                    cancellationToken,
                    allowEmptyOverrides: request.SelectedRelativePaths is null || manifestFiles.Count > 0)
                .ConfigureAwait(false);

            var totalSkippedMissing = collected.SkippedMissingFileCount + hashMissingCount + writeResult.SkippedMissingFileCount;
            if (!writeResult.ArchiveWritten)
            {
                return new ModpackExportResult(
                    false,
                    ModpackExportFailureReason.NoSelectedFiles,
                    SkippedMissingFileCount: totalSkippedMissing);
            }
            logger.LogInformation(
                "Modrinth modpack export completed. InstanceDirectory={InstanceDirectory} ManifestFileCount={ManifestFileCount} OverrideFileCount={OverrideFileCount} SkippedMissingFileCount={SkippedMissingFileCount}",
                request.Instance.InstanceDirectory,
                manifestFiles.Count,
                writeResult.WrittenOverrideFileCount,
                totalSkippedMissing);
            logger.LogDebug("Modrinth modpack export path resolved. OutputArchivePath={OutputArchivePath}", writeResult.OutputArchivePath);

            return new ModpackExportResult(
                true,
                OutputArchivePath: writeResult.OutputArchivePath,
                ManifestFileCount: manifestFiles.Count,
                OverrideFileCount: writeResult.WrittenOverrideFileCount,
                SkippedMissingFileCount: totalSkippedMissing);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException exception)
        {
            logger.LogWarning(exception, "Modrinth modpack export API request timed out. InstanceDirectory={InstanceDirectory}", request.Instance.InstanceDirectory);
            return Failure(ModpackExportFailureReason.ModrinthApiFailed);
        }
        catch (HttpRequestException exception)
        {
            logger.LogWarning(exception, "Modrinth modpack export API request failed. InstanceDirectory={InstanceDirectory}", request.Instance.InstanceDirectory);
            return Failure(ModpackExportFailureReason.ModrinthApiFailed);
        }
        catch (JsonException exception)
        {
            logger.LogWarning(exception, "Modrinth modpack export API response was invalid. InstanceDirectory={InstanceDirectory}", request.Instance.InstanceDirectory);
            return Failure(ModpackExportFailureReason.ModrinthApiFailed);
        }
        catch (IOException exception)
        {
            logger.LogError(exception, "Modrinth modpack export file operation failed. InstanceDirectory={InstanceDirectory}", request.Instance.InstanceDirectory);
            return Failure(ModpackExportFailureReason.FileSystemError);
        }
        catch (UnauthorizedAccessException exception)
        {
            logger.LogError(exception, "Modrinth modpack export file access failed. InstanceDirectory={InstanceDirectory}", request.Instance.InstanceDirectory);
            return Failure(ModpackExportFailureReason.FileSystemError);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Modrinth modpack export failed unexpectedly. InstanceDirectory={InstanceDirectory}", request.Instance.InstanceDirectory);
            return Failure(ModpackExportFailureReason.UnexpectedError);
        }
    }

    private async Task<(IReadOnlyList<ResolvedCandidate> Candidates, int MissingCount)> CreateCandidatesAsync(
        IReadOnlyList<ModpackExportFileCandidate> candidates,
        IProgress<LauncherProgress>? progress,
        CancellationToken cancellationToken)
    {
        // 对普通文件计算双哈希，目录或不支持条目直接进入 override，不丢弃用户内容。
        var result = new List<ResolvedCandidate>(candidates.Count);
        var missingCount = 0;
        var hashableCount = candidates.Count(candidate => !candidate.IsOverrideOnly);
        var hashedCount = 0;

        if (hashableCount > 0)
        {
            progress?.Report(new LauncherProgress(
                ExportProgressStages.HashingFiles,
                $"0/{hashableCount}",
                HashStartPercent));
        }

        var lastReportTimestamp = Stopwatch.GetTimestamp();
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (candidate.IsOverrideOnly)
            {
                result.Add(ResolvedCandidate.OverrideOnly(candidate));
                continue;
            }

            try
            {
                var hashes = await ComputeHashesAsync(candidate.SourcePath, cancellationToken).ConfigureAwait(false);
                result.Add(new ResolvedCandidate(
                    candidate.SourcePath,
                    candidate.OverridePath,
                    IsOverrideOnly: false,
                    hashes.Sha1,
                    hashes.Sha512,
                    hashes.SizeBytes));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                missingCount++;
                logger.LogWarning(
                    exception,
                    "Skipped export file that disappeared before hashing. FilePath={FilePath}",
                    candidate.SourcePath);
            }
            catch (Exception exception) when (
                exception is IOException
                or UnauthorizedAccessException
                or CryptographicException
                or ArgumentException
                or NotSupportedException)
            {
                logger.LogWarning(
                    exception,
                    "Failed to hash export file for Modrinth lookup; it will be written to overrides. FilePath={FilePath}",
                    candidate.SourcePath);
                result.Add(ResolvedCandidate.OverrideOnly(candidate));
            }
            finally
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    hashedCount++;
                    if (hashableCount > 0
                        && (hashedCount == hashableCount
                            || Stopwatch.GetElapsedTime(lastReportTimestamp) >= ProgressReportInterval))
                    {
                        lastReportTimestamp = Stopwatch.GetTimestamp();
                        var percent = HashStartPercent
                            + ((HashEndPercent - HashStartPercent) * hashedCount / hashableCount);
                        progress?.Report(new LauncherProgress(
                            ExportProgressStages.HashingFiles,
                            $"{hashedCount}/{hashableCount}",
                            percent));
                    }
                }
            }
        }

        return (result, missingCount);
    }

    private async Task<IReadOnlyDictionary<string, ModrinthApiClient.ModrinthVersionFileMatch>> ResolveMatchesAsync(
        IReadOnlyList<ResolvedCandidate> candidates,
        IProgress<LauncherProgress>? progress,
        CancellationToken cancellationToken)
    {
        // 哈希查询批量执行，结果以规范路径关联，防止同名不同目录文件错配。
        var hashes = candidates
            .Where(candidate => !candidate.IsOverrideOnly)
            .Select(candidate => candidate.Sha1)
            .Where(hash => !string.IsNullOrWhiteSpace(hash))
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (hashes.Length == 0)
            return new Dictionary<string, ModrinthApiClient.ModrinthVersionFileMatch>(StringComparer.OrdinalIgnoreCase);

        progress?.Report(new LauncherProgress(
            ExportProgressStages.ResolvingOnlineFiles,
            $"0/{hashes.Length}",
            ResolveStartPercent));

        var combined = new Dictionary<string, ModrinthApiClient.ModrinthVersionFileMatch>(StringComparer.OrdinalIgnoreCase);
        var resolvedCount = 0;
        foreach (var batch in hashes.Chunk(HashBatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batchMatches = await apiClient.GetVersionFileMatchesAsync(batch, cancellationToken).ConfigureAwait(false);
            foreach (var pair in batchMatches)
                combined[pair.Key] = pair.Value;

            resolvedCount += batch.Length;
            var percent = ResolveStartPercent
                + ((ResolveEndPercent - ResolveStartPercent) * resolvedCount / hashes.Length);
            progress?.Report(new LauncherProgress(
                ExportProgressStages.ResolvingOnlineFiles,
                $"{resolvedCount}/{hashes.Length}",
                percent));
        }

        return combined;
    }

    private static async Task<(string Sha1, string Sha512, long SizeBytes)> ComputeHashesAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 81920,
            useAsync: true);
        using var sha1 = SHA1.Create();
        using var sha512 = SHA512.Create();
        var buffer = new byte[81920];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;

            sha1.TransformBlock(buffer, 0, read, null, 0);
            sha512.TransformBlock(buffer, 0, read, null, 0);
        }

        sha1.TransformFinalBlock([], 0, 0);
        sha512.TransformFinalBlock([], 0, 0);
        return (
            Convert.ToHexString(sha1.Hash!).ToLowerInvariant(),
            Convert.ToHexString(sha512.Hash!).ToLowerInvariant(),
            stream.Length);
    }

    private static ModrinthManifest CreateManifest(
        ModpackExportRequest request,
        IReadOnlyList<ModrinthManifestFile> files)
    {
        // Loader 依赖与 Minecraft 版本写入 dependencies，客户端据此重建游戏基底。
        var dependencies = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["minecraft"] = request.Instance.MinecraftVersion.Trim()
        };
        if (request.Instance.Loader is not LoaderKind.Vanilla)
            dependencies[ResolveLoaderId(request.Instance.Loader)] = request.Instance.LoaderVersion!.Trim();

        return new ModrinthManifest(
            1,
            "minecraft",
            request.Version.Trim(),
            request.Name.Trim(),
            request.Description?.Trim() ?? string.Empty,
            files,
            dependencies);
    }

    private static string ResolveLoaderId(LoaderKind loader)
    {
        return loader switch
        {
            LoaderKind.Forge => "forge",
            LoaderKind.Fabric => "fabric-loader",
            LoaderKind.NeoForge => "neoforge",
            LoaderKind.Quilt => "quilt-loader",
            _ => throw new InvalidOperationException($"Unsupported Modrinth loader: {loader}")
        };
    }

    private static ModpackExportResult Failure(ModpackExportFailureReason reason) => new(false, reason);

    private sealed record ResolvedCandidate(
        string SourcePath,
        string OverridePath,
        bool IsOverrideOnly,
        string? Sha1,
        string? Sha512,
        long? SizeBytes)
    {
        public static ResolvedCandidate OverrideOnly(ModpackExportFileCandidate candidate) => new(
            candidate.SourcePath,
            candidate.OverridePath,
            IsOverrideOnly: true,
            Sha1: null,
            Sha512: null,
            SizeBytes: null);
    }

    private sealed record ModrinthManifest(
        [property: JsonPropertyName("formatVersion")] int FormatVersion,
        [property: JsonPropertyName("game")] string Game,
        [property: JsonPropertyName("versionId")] string VersionId,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("summary")] string Summary,
        [property: JsonPropertyName("files")] IReadOnlyList<ModrinthManifestFile> Files,
        [property: JsonPropertyName("dependencies")] IReadOnlyDictionary<string, string> Dependencies);

    private sealed record ModrinthManifestFile(
        [property: JsonPropertyName("path")] string Path,
        [property: JsonPropertyName("hashes")] ModrinthManifestHashes Hashes,
        [property: JsonPropertyName("env")] ModrinthManifestEnvironment? Environment,
        [property: JsonPropertyName("downloads")] IReadOnlyList<string> Downloads,
        [property: JsonPropertyName("fileSize")] long FileSize);

    private sealed record ModrinthManifestHashes(
        [property: JsonPropertyName("sha1")] string Sha1,
        [property: JsonPropertyName("sha512")] string? Sha512);

    private sealed record ModrinthManifestEnvironment(
        [property: JsonPropertyName("client")] string Client,
        [property: JsonPropertyName("server")] string Server);
}
