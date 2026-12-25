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
using Launcher.Application.Services;
using Launcher.Domain.Models;
using Launcher.Infrastructure.Minecraft;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Modpacks;

internal sealed class ModpackExportCandidateCollector
{
    private const double CollectStartPercent = 2;
    private const double CollectEndPercent = 12;
    private const double HashStartPercent = 12;
    private const double HashEndPercent = 38;
    private static readonly TimeSpan ProgressReportInterval = TimeSpan.FromMilliseconds(50);

    private readonly IModService modService;
    private readonly ILocalResourcePackService resourcePackService;
    private readonly ILocalShaderPackService shaderPackService;
    private readonly ILogger logger;

    public ModpackExportCandidateCollector(
        IModService modService,
        ILocalResourcePackService resourcePackService,
        ILocalShaderPackService shaderPackService,
        ILogger logger)
    {
        this.modService = modService;
        this.resourcePackService = resourcePackService;
        this.shaderPackService = shaderPackService;
        this.logger = logger;
    }

    public async Task<ModpackExportCandidateCollection> CollectAsync(
        ModpackExportRequest request,
        IProgress<LauncherProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (request.SelectedRelativePaths is not null)
            return await CollectSelectedPathsAsync(request, progress, cancellationToken).ConfigureAwait(false);

        return await CollectLegacyAsync(request, progress, cancellationToken).ConfigureAwait(false);
    }

    public static IReadOnlyList<ModpackExportArchiveFile> CollectConfigFiles(string instanceDirectory)
    {
        var configDirectory = Path.Combine(instanceDirectory, "config");
        if (!Directory.Exists(configDirectory))
            return [];

        return Directory.EnumerateFiles(configDirectory, "*", SearchOption.AllDirectories)
            .Select(filePath => CreateConfigFile(configDirectory, filePath))
            .Where(file => file is not null)
            .Cast<ModpackExportArchiveFile>()
            .ToArray();
    }

    private async Task<ModpackExportCandidateCollection> CollectSelectedPathsAsync(
        ModpackExportRequest request,
        IProgress<LauncherProgress>? progress,
        CancellationToken cancellationToken)
    {
        var normalizedRoot = Path.GetFullPath(request.Instance.InstanceDirectory);
        var normalizedOutput = Path.GetFullPath(request.OutputArchivePath);
        var excludedRootStems = BuildExcludedRootVersionStems(normalizedRoot, request.Instance);
        var computeCurseForgeFingerprints = !request.BundleAllFilesLocally && request.Kind is ModpackExportKind.CurseForge;

        var rawPaths = request.SelectedRelativePaths!;
        var totalPaths = rawPaths.Count;
        var candidates = new List<ModpackExportFileCandidate>(totalPaths);
        var fingerprintCandidateIndices = new List<int>();
        var seenRelativePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skippedMissingCount = 0;

        progress?.Report(new LauncherProgress(
            ExportProgressStages.CollectingFiles,
            totalPaths > 0 ? $"0/{totalPaths}" : string.Empty,
            CollectStartPercent));

        var lastReportTimestamp = Stopwatch.GetTimestamp();
        for (var index = 0; index < totalPaths; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var rawPath = rawPaths[index];
            var processed = index + 1;
            if (!TryNormalizeRelativePath(rawPath, out var relativePath))
            {
                logger.LogWarning(
                    "Skipped invalid relative path during modpack export. InstanceDirectory={InstanceDirectory} RelativePath={RelativePath}",
                    normalizedRoot,
                    rawPath);
                ReportCollectProgressIfDue(progress, processed, totalPaths, ref lastReportTimestamp);
                continue;
            }

            if (!seenRelativePaths.Add(relativePath))
            {
                ReportCollectProgressIfDue(progress, processed, totalPaths, ref lastReportTimestamp);
                continue;
            }

            if (IsPathExcluded(relativePath, excludedRootStems))
            {
                logger.LogWarning(
                    "Blocked excluded path during modpack export. InstanceDirectory={InstanceDirectory} RelativePath={RelativePath}",
                    normalizedRoot,
                    relativePath);
                ReportCollectProgressIfDue(progress, processed, totalPaths, ref lastReportTimestamp);
                continue;
            }

            string fullPath;
            try
            {
                var combined = Path.Combine(
                    normalizedRoot,
                    relativePath.Replace('/', Path.DirectorySeparatorChar));
                fullPath = MinecraftPathGuard.EnsureWithin(combined, normalizedRoot, "Export file");
                MinecraftPathGuard.EnsureNoReparsePoints(normalizedRoot, fullPath, "Export file");
            }
            catch (Exception exception) when (exception is InvalidDataException or ArgumentException or NotSupportedException or PathTooLongException)
            {
                logger.LogWarning(
                    exception,
                    "Blocked unsafe export file path. InstanceDirectory={InstanceDirectory} RelativePath={RelativePath}",
                    normalizedRoot,
                    relativePath);
                ReportCollectProgressIfDue(progress, processed, totalPaths, ref lastReportTimestamp);
                continue;
            }

            if (string.Equals(fullPath, normalizedOutput, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning(
                    "Skipped export output archive path inside instance directory. OutputArchivePath={OutputArchivePath}",
                    normalizedOutput);
                ReportCollectProgressIfDue(progress, processed, totalPaths, ref lastReportTimestamp);
                continue;
            }

            if (!File.Exists(fullPath))
            {
                skippedMissingCount++;
                logger.LogWarning(
                    "Skipped missing file selected for modpack export. InstanceDirectory={InstanceDirectory} RelativePath={RelativePath}",
                    normalizedRoot,
                    relativePath);
                ReportCollectProgressIfDue(progress, processed, totalPaths, ref lastReportTimestamp);
                continue;
            }

            var isPlatformResolvable = !request.BundleAllFilesLocally
                && IsPlatformResolvableCandidate(relativePath, request.Kind);
            candidates.Add(new ModpackExportFileCandidate(
                fullPath,
                relativePath,
                Fingerprint: null,
                IsOverrideOnly: !isPlatformResolvable));
            if (computeCurseForgeFingerprints && isPlatformResolvable)
                fingerprintCandidateIndices.Add(candidates.Count - 1);

            ReportCollectProgressIfDue(progress, processed, totalPaths, ref lastReportTimestamp);
        }

        if (computeCurseForgeFingerprints && fingerprintCandidateIndices.Count > 0)
        {
            var hashTotal = fingerprintCandidateIndices.Count;
            progress?.Report(new LauncherProgress(
                ExportProgressStages.HashingFiles,
                $"0/{hashTotal}",
                HashStartPercent));

            var hashReportTimestamp = Stopwatch.GetTimestamp();
            for (var i = 0; i < hashTotal; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var candidateIndex = fingerprintCandidateIndices[i];
                var candidate = candidates[candidateIndex];
                var fingerprint = await TryComputeCurseForgeFingerprintAsync(candidate.SourcePath, cancellationToken)
                    .ConfigureAwait(false);
                candidates[candidateIndex] = candidate with { Fingerprint = fingerprint };

                var hashedCount = i + 1;
                if (hashedCount == hashTotal
                    || Stopwatch.GetElapsedTime(hashReportTimestamp) >= ProgressReportInterval)
                {
                    hashReportTimestamp = Stopwatch.GetTimestamp();
                    var percent = HashStartPercent + ((HashEndPercent - HashStartPercent) * hashedCount / hashTotal);
                    progress?.Report(new LauncherProgress(
                        ExportProgressStages.HashingFiles,
                        $"{hashedCount}/{hashTotal}",
                        percent));
                }
            }
        }

        return new ModpackExportCandidateCollection(candidates, skippedMissingCount);
    }

    private async Task<ModpackExportCandidateCollection> CollectLegacyAsync(
        ModpackExportRequest request,
        IProgress<LauncherProgress>? progress,
        CancellationToken cancellationToken)
    {
        progress?.Report(new LauncherProgress(ExportProgressStages.CollectingFiles, string.Empty, CollectStartPercent));
        var computeCurseForgeFingerprints = !request.BundleAllFilesLocally && request.Kind is ModpackExportKind.CurseForge;
        var candidates = new List<ModpackExportFileCandidate>();
        if (request.IncludeMods)
        {
            var mods = await modService.GetModsAsync(request.Instance, cancellationToken).ConfigureAwait(false);
            foreach (var mod in mods.Where(mod => mod.IsEnabled))
            {
                var relativePath = $"mods/{Path.GetFileName(mod.FullPath)}";
                candidates.Add(request.BundleAllFilesLocally
                    ? CreateOverrideOnlyCandidate(mod.FullPath, relativePath)
                    : await CreateCandidateAsync(
                            mod.FullPath,
                            relativePath,
                            computeCurseForgeFingerprints,
                            cancellationToken)
                        .ConfigureAwait(false));
            }

            if (request.IncludeDisabledMods)
            {
                foreach (var mod in mods.Where(mod => !mod.IsEnabled))
                    candidates.Add(CreateOverrideOnlyCandidate(mod.FullPath, $"mods/{Path.GetFileName(mod.FullPath)}"));
            }
        }

        if (request.IncludeResourcePacks)
        {
            var resourcePacks = await resourcePackService.GetResourcePacksAsync(request.Instance, cancellationToken)
                .ConfigureAwait(false);
            foreach (var resourcePack in resourcePacks)
            {
                var relativePath = $"resourcepacks/{Path.GetFileName(resourcePack.FullPath)}";
                candidates.Add(request.BundleAllFilesLocally
                    ? CreateOverrideOnlyCandidate(resourcePack.FullPath, relativePath)
                    : await CreateCandidateAsync(
                            resourcePack.FullPath,
                            relativePath,
                            computeCurseForgeFingerprints,
                            cancellationToken)
                        .ConfigureAwait(false));
            }
        }

        if (request.IncludeShaderPacks)
        {
            var shaderPacks = await shaderPackService.GetShaderPacksAsync(request.Instance, cancellationToken)
                .ConfigureAwait(false);
            foreach (var shaderPack in shaderPacks)
            {
                var relativePath = $"shaderpacks/{Path.GetFileName(shaderPack.FullPath)}";
                candidates.Add(request.BundleAllFilesLocally
                    ? CreateOverrideOnlyCandidate(shaderPack.FullPath, relativePath)
                    : await CreateCandidateAsync(
                            shaderPack.FullPath,
                            relativePath,
                            computeCurseForgeFingerprints,
                            cancellationToken)
                        .ConfigureAwait(false));
            }
        }

        var existingCandidates = candidates
            .Where(candidate => File.Exists(candidate.SourcePath))
            .ToArray();
        progress?.Report(new LauncherProgress(
            ExportProgressStages.CollectingFiles,
            string.Empty,
            computeCurseForgeFingerprints ? HashEndPercent : CollectEndPercent));
        return new ModpackExportCandidateCollection(existingCandidates, SkippedMissingFileCount: 0);
    }

    private async Task<ModpackExportFileCandidate> CreateCandidateAsync(
        string sourcePath,
        string relativePath,
        bool computeCurseForgeFingerprint,
        CancellationToken cancellationToken)
    {
        var normalizedPath = Path.GetFullPath(sourcePath);
        long? fingerprint = computeCurseForgeFingerprint
            ? await TryComputeCurseForgeFingerprintAsync(normalizedPath, cancellationToken).ConfigureAwait(false)
            : null;

        return new ModpackExportFileCandidate(
            normalizedPath,
            relativePath,
            fingerprint,
            IsOverrideOnly: false);
    }

    private async Task<long?> TryComputeCurseForgeFingerprintAsync(
        string normalizedPath,
        CancellationToken cancellationToken)
    {
        try
        {
            return await CurseForgeFingerprintUtility.ComputeFileFingerprintAsync(normalizedPath, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException)
        {
            logger.LogWarning(
                exception,
                "Failed to fingerprint export file; it will be written to overrides. FilePath={FilePath}",
                normalizedPath);
            return null;
        }
    }

    private static void ReportCollectProgressIfDue(
        IProgress<LauncherProgress>? progress,
        int processed,
        int total,
        ref long lastReportTimestamp)
    {
        if (progress is null || total <= 0)
            return;

        if (processed != total && Stopwatch.GetElapsedTime(lastReportTimestamp) < ProgressReportInterval)
            return;

        lastReportTimestamp = Stopwatch.GetTimestamp();
        var percent = CollectStartPercent + ((CollectEndPercent - CollectStartPercent) * processed / total);
        progress.Report(new LauncherProgress(
            ExportProgressStages.CollectingFiles,
            $"{processed}/{total}",
            percent));
    }

    private static ModpackExportFileCandidate CreateOverrideOnlyCandidate(
        string sourcePath,
        string relativePath)
    {
        return new ModpackExportFileCandidate(
            Path.GetFullPath(sourcePath),
            relativePath,
            Fingerprint: null,
            IsOverrideOnly: true);
    }

    internal static bool IsPlatformResolvableCandidate(string relativePath, ModpackExportKind kind)
    {
        var firstSlash = relativePath.IndexOf('/');
        if (firstSlash <= 0)
            return false;

        // 仅根目录直接存放的资源文件支持平台哈希映射，嵌套文件统一写入 overrides 以保持原目录结构。
        if (relativePath.IndexOf('/', firstSlash + 1) >= 0)
            return false;

        var topDirectory = relativePath[..firstSlash];
        var fileName = relativePath[(firstSlash + 1)..];
        if (topDirectory.Equals("mods", StringComparison.OrdinalIgnoreCase))
            return fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);

        if (topDirectory.Equals("resourcepacks", StringComparison.OrdinalIgnoreCase)
            || topDirectory.Equals("shaderpacks", StringComparison.OrdinalIgnoreCase))
        {
            return fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        }

        if (kind is ModpackExportKind.Modrinth
            && topDirectory.Equals("datapacks", StringComparison.OrdinalIgnoreCase))
        {
            return fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool TryNormalizeRelativePath(string rawPath, out string normalizedPath)
    {
        normalizedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath))
            return false;

        var replaced = rawPath.Trim().Replace('\\', '/');
        if (replaced.StartsWith('/') || Path.IsPathRooted(replaced))
            return false;

        var segments = replaced.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            return false;

        foreach (var segment in segments)
        {
            if (segment is "." or ".." || segment.Contains(':', StringComparison.Ordinal))
                return false;
        }

        normalizedPath = string.Join('/', segments);
        return true;
    }

    private static bool IsPathExcluded(string normalizedRelativePath, IReadOnlySet<string> excludedRootStems)
    {
        var segments = normalizedRelativePath.Split('/');
        var currentPath = string.Empty;
        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            currentPath = i == 0 ? segment : $"{currentPath}/{segment}";
            var isDirectory = i < segments.Length - 1;
            if (InstanceExportExclusionPolicy.ShouldExclude(
                    currentPath,
                    segment,
                    isDirectory,
                    excludedRootStems))
            {
                return true;
            }
        }

        return false;
    }

    private static HashSet<string> BuildExcludedRootVersionStems(string normalizedRoot, GameInstance instance)
    {
        var stems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var trimmedRoot = Path.TrimEndingDirectorySeparator(normalizedRoot);
        var folderName = Path.GetFileName(trimmedRoot);
        if (!string.IsNullOrWhiteSpace(folderName))
            stems.Add(folderName);
        if (!string.IsNullOrWhiteSpace(instance.VersionName))
            stems.Add(instance.VersionName.Trim());
        if (!string.IsNullOrWhiteSpace(instance.Name))
            stems.Add(instance.Name.Trim());
        return stems;
    }

    private static ModpackExportArchiveFile? CreateConfigFile(string configDirectory, string filePath)
    {
        var relativePath = Path.GetRelativePath(configDirectory, filePath)
            .Replace(Path.DirectorySeparatorChar, '/')
            .Replace(Path.AltDirectorySeparatorChar, '/');
        if (string.IsNullOrWhiteSpace(relativePath) || relativePath.StartsWith("../", StringComparison.Ordinal))
            return null;

        return new ModpackExportArchiveFile(Path.GetFullPath(filePath), $"config/{relativePath}");
    }
}

internal sealed record ModpackExportCandidateCollection(
    IReadOnlyList<ModpackExportFileCandidate> Candidates,
    int SkippedMissingFileCount);

internal sealed record ModpackExportFileCandidate(
    string SourcePath,
    string OverridePath,
    long? Fingerprint,
    bool IsOverrideOnly);

internal sealed record ModpackExportArchiveFile(string SourcePath, string RelativePath);
