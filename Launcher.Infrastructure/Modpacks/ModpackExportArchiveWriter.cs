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
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Launcher.Domain.Models;

namespace Launcher.Infrastructure.Modpacks;

internal sealed record ModpackExportArchiveWriteResult(
    string OutputArchivePath,
    int WrittenOverrideFileCount,
    int SkippedMissingFileCount,
    bool ArchiveWritten = true);

internal sealed class ModpackExportArchiveWriter
{
    private const double WriteStartPercent = 55;
    private const double WriteEndPercent = 96;
    private const double FinalizingPercent = 98;
    private static readonly TimeSpan ProgressReportInterval = TimeSpan.FromMilliseconds(50);

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public async Task<ModpackExportArchiveWriteResult> WriteAsync<TManifest>(
        string outputArchivePath,
        string manifestEntryName,
        TManifest manifest,
        IReadOnlyList<ModpackExportArchiveFile> overrideFiles,
        IProgress<LauncherProgress>? progress,
        CancellationToken cancellationToken,
        bool allowEmptyOverrides = true)
    {
        var outputPath = Path.GetFullPath(outputArchivePath);
        var tempPath = CreateTempArchivePath(outputPath);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(tempPath)!);
            var (writtenCount, skippedMissingCount) = await WriteArchiveAsync(
                    tempPath,
                    manifestEntryName,
                    manifest,
                    overrideFiles,
                    progress,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!allowEmptyOverrides && writtenCount == 0)
            {
                TryDeleteFile(tempPath);
                return new ModpackExportArchiveWriteResult(outputPath, 0, skippedMissingCount, ArchiveWritten: false);
            }

            progress?.Report(new LauncherProgress(
                ExportProgressStages.FinalizingArchive,
                string.Empty,
                FinalizingPercent));
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            File.Move(tempPath, outputPath, overwrite: true);
            return new ModpackExportArchiveWriteResult(outputPath, writtenCount, skippedMissingCount);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    private static async Task<(int WrittenCount, int SkippedMissingCount)> WriteArchiveAsync<TManifest>(
        string archivePath,
        string manifestEntryName,
        TManifest manifest,
        IReadOnlyList<ModpackExportArchiveFile> overrideFiles,
        IProgress<LauncherProgress>? progress,
        CancellationToken cancellationToken)
    {
        var uniqueOverrides = DeduplicateOverrideFiles(overrideFiles);
        var totalFiles = uniqueOverrides.Count;
        var totalBytes = ComputeTotalBytes(uniqueOverrides);

        progress?.Report(new LauncherProgress(
            ExportProgressStages.WritingArchive,
            totalFiles > 0 ? $"0/{totalFiles}" : string.Empty,
            WriteStartPercent));

        await using var stream = File.Create(archivePath);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false);

        var manifestEntry = archive.CreateEntry(manifestEntryName, CompressionLevel.Optimal);
        await using (var manifestStream = manifestEntry.Open())
        {
            await JsonSerializer.SerializeAsync(
                    manifestStream,
                    manifest,
                    ManifestJsonOptions,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var writtenCount = 0;
        var skippedMissingCount = 0;
        long processedBytes = 0;
        var lastReportTimestamp = Stopwatch.GetTimestamp();
        var buffer = new byte[81920];

        for (var index = 0; index < totalFiles; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (entryName, sourcePath) = uniqueOverrides[index];
            var processedFiles = index + 1;
            var written = await AddOverrideFileAsync(
                    archive,
                    entryName,
                    sourcePath,
                    buffer,
                    bytesCopied =>
                    {
                        processedBytes += bytesCopied;
                        ReportWriteProgressIfDue(
                            progress,
                            processedFiles,
                            totalFiles,
                            processedBytes,
                            totalBytes,
                            force: false,
                            ref lastReportTimestamp);
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            if (written)
                writtenCount++;
            else
                skippedMissingCount++;

            ReportWriteProgressIfDue(
                progress,
                processedFiles,
                totalFiles,
                processedBytes,
                totalBytes,
                force: processedFiles == totalFiles,
                ref lastReportTimestamp);
        }

        if (totalFiles == 0)
        {
            progress?.Report(new LauncherProgress(
                ExportProgressStages.WritingArchive,
                string.Empty,
                WriteEndPercent));
        }

        return (writtenCount, skippedMissingCount);
    }

    private static List<(string EntryName, string SourcePath)> DeduplicateOverrideFiles(
        IReadOnlyList<ModpackExportArchiveFile> overrideFiles)
    {
        var result = new List<(string EntryName, string SourcePath)>(overrideFiles.Count);
        var writtenEntryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in overrideFiles)
        {
            var entryName = $"overrides/{file.RelativePath}"
                .Replace(Path.DirectorySeparatorChar, '/')
                .Replace(Path.AltDirectorySeparatorChar, '/');
            if (writtenEntryNames.Add(entryName))
                result.Add((entryName, file.SourcePath));
        }

        return result;
    }

    private static long ComputeTotalBytes(IReadOnlyList<(string EntryName, string SourcePath)> files)
    {
        long total = 0;
        foreach (var (_, sourcePath) in files)
        {
            try
            {
                var info = new FileInfo(sourcePath);
                if (info.Exists && info.Length > 0)
                    total += info.Length;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        return total;
    }

    private static async Task<bool> AddOverrideFileAsync(
        ZipArchive archive,
        string entryName,
        string sourcePath,
        byte[] buffer,
        Action<int> onBytesCopied,
        CancellationToken cancellationToken)
    {
        FileStream source;
        try
        {
            // 先打开源文件再创建 ZipEntry，避免文件在导出中途被删时在压缩包里留下空条目。
            source = new FileStream(
                sourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: buffer.Length,
                useAsync: true);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }

        await using (source)
        {
            var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
            await using var destination = entry.Open();
            while (true)
            {
                var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;

                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                onBytesCopied(read);
            }

            return true;
        }
    }

    private static void ReportWriteProgressIfDue(
        IProgress<LauncherProgress>? progress,
        int processedFiles,
        int totalFiles,
        long processedBytes,
        long totalBytes,
        bool force,
        ref long lastReportTimestamp)
    {
        if (progress is null || totalFiles <= 0)
            return;

        if (!force && Stopwatch.GetElapsedTime(lastReportTimestamp) < ProgressReportInterval)
            return;

        lastReportTimestamp = Stopwatch.GetTimestamp();
        var ratio = totalBytes > 0
            ? Math.Clamp((double)processedBytes / totalBytes, 0d, 1d)
            : Math.Clamp((double)processedFiles / totalFiles, 0d, 1d);
        var percent = WriteStartPercent + ((WriteEndPercent - WriteStartPercent) * ratio);
        progress.Report(new LauncherProgress(
            ExportProgressStages.WritingArchive,
            $"{processedFiles}/{totalFiles}",
            percent));
    }

    private static string CreateTempArchivePath(string outputPath)
    {
        var directory = Path.GetDirectoryName(outputPath);
        var fileName = Path.GetFileName(outputPath);
        return Path.Combine(directory!, $".{fileName}.{Guid.NewGuid():N}.tmp");
    }

    private static void TryDeleteFile(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
                File.Delete(filePath);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
