/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, version 3.
 *
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace Launcher.Infrastructure.Updates;

public static class LauncherUpdateStartupCoordinator
{
    internal const string ConfirmationArgument = "--confirm-update";

    public static bool TryStartPendingRecovery(
        string[] args,
        string? currentExecutablePath,
        int currentProcessId)
    {
        var files = new LauncherUpdateFileOperations();
        return TryStartPendingRecovery(
            args,
            currentExecutablePath,
            currentProcessId,
            files,
            startInfo =>
            {
                using var process = Process.Start(startInfo);
                return process is not null;
            });
    }

    internal static bool TryStartPendingRecovery(
        string[] args,
        string? currentExecutablePath,
        int currentProcessId,
        ILauncherUpdateFileOperations files,
        Func<ProcessStartInfo, bool> startProcess)
    {
        if (TryGetConfirmationId(args, out _) || string.IsNullOrWhiteSpace(currentExecutablePath))
            return false;

        using var transactionLock = LauncherUpdateTransactionLock.TryAcquire(currentExecutablePath, TimeSpan.FromSeconds(5));
        if (transactionLock is null)
            return false;

        // If an updater apply process is currently running (e.g. waiting for confirmation), do not preempt it.
        if (LauncherUpdateTransactionLock.IsApplyActive(currentExecutablePath))
            return false;

        var markerPath = LauncherUpdateTransaction.GetMarkerPath(currentExecutablePath);
        LauncherUpdateTransaction? transaction;
        try
        {
            transaction = files.ReadTransaction(markerPath);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            TryDelete(files, markerPath);
            return false;
        }

        if (transaction is null)
            return false;

        if (!string.Equals(
                Path.GetFullPath(transaction.TargetPath),
                Path.GetFullPath(currentExecutablePath),
                StringComparison.OrdinalIgnoreCase)
            || !transaction.HasValidDerivedPaths())
        {
            // Portable directory moved, exe renamed, or marker corrupted: clear stale marker so startup never bricks.
            TryDelete(files, markerPath);
            return false;
        }

        if (IsConfirmed(files, transaction))
        {
            TryDelete(files, transaction.BackupPath);
            TryDelete(files, transaction.CandidatePath);
            TryDelete(files, transaction.ConfirmationPath);
            TryDelete(files, transaction.MarkerPath);
            return false;
        }

        if (!files.Exists(transaction.BackupPath))
        {
            TryDelete(files, transaction.CandidatePath);
            TryDelete(files, transaction.ConfirmationPath);
            TryDelete(files, transaction.MarkerPath);
            return false;
        }

        if (!string.IsNullOrWhiteSpace(transaction.ExpectedTargetSha256)
            && !CurrentExecutableMatchesExpectedHash(files, currentExecutablePath, transaction.ExpectedTargetSha256))
        {
            // User manually replaced the launcher executable with another build; do not overwrite it with old backup.
            TryDelete(files, transaction.BackupPath);
            TryDelete(files, transaction.CandidatePath);
            TryDelete(files, transaction.ConfirmationPath);
            TryDelete(files, transaction.MarkerPath);
            return false;
        }

        if (!files.Exists(transaction.UpdaterPath))
        {
            // Cached updater was removed or quarantined; clear stale marker so the launcher remains launchable.
            TryDelete(files, transaction.CandidatePath);
            TryDelete(files, transaction.ConfirmationPath);
            TryDelete(files, transaction.MarkerPath);
            return false;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = transaction.UpdaterPath,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("--recover-update");
        startInfo.ArgumentList.Add("--pid");
        startInfo.ArgumentList.Add(currentProcessId.ToString());
        startInfo.ArgumentList.Add("--target");
        startInfo.ArgumentList.Add(Path.GetFullPath(currentExecutablePath));
        startInfo.ArgumentList.Add("--log-dir");
        startInfo.ArgumentList.Add(transaction.LogDirectory);
        startInfo.ArgumentList.Add("--restart");
        try
        {
            return startProcess(startInfo);
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    public static bool TryConfirmStartup(string[] args, string? currentExecutablePath)
    {
        return TryConfirmStartup(args, currentExecutablePath, out _);
    }

    public static bool TryConfirmStartup(
        string[] args,
        string? currentExecutablePath,
        out string? updaterPath)
    {
        return TryConfirmStartup(
            args,
            currentExecutablePath,
            new LauncherUpdateFileOperations(),
            out updaterPath);
    }

    internal static bool TryConfirmStartup(
        string[] args,
        string? currentExecutablePath,
        ILauncherUpdateFileOperations files)
    {
        return TryConfirmStartup(args, currentExecutablePath, files, out _);
    }

    internal static bool TryConfirmStartup(
        string[] args,
        string? currentExecutablePath,
        ILauncherUpdateFileOperations files,
        out string? updaterPath)
    {
        updaterPath = null;
        if (!TryGetConfirmationId(args, out var confirmationId)
            || string.IsNullOrWhiteSpace(currentExecutablePath))
        {
            return false;
        }

        var markerPath = LauncherUpdateTransaction.GetMarkerPath(currentExecutablePath);
        LauncherUpdateTransaction? transaction = null;
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                transaction = files.ReadTransaction(markerPath);
                break;
            }
            catch (Exception exception) when (attempt < 5 && exception is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(50);
            }
        }

        if (transaction is null
            || !transaction.HasValidDerivedPaths()
            || !string.Equals(transaction.TransactionId, confirmationId, StringComparison.Ordinal)
            || !string.Equals(
                Path.GetFullPath(transaction.TargetPath),
                Path.GetFullPath(currentExecutablePath),
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        files.WriteAllTextAndFlush(transaction.ConfirmationPath, transaction.TransactionId);
        updaterPath = transaction.UpdaterPath;
        return true;
    }

    private static bool CurrentExecutableMatchesExpectedHash(
        ILauncherUpdateFileOperations files,
        string currentExecutablePath,
        string expectedSha256)
    {
        try
        {
            var actualHex = Convert.ToHexString(files.ComputeSha256(currentExecutablePath)).ToLowerInvariant();
            return string.Equals(actualHex, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Cannot verify due to transient lock: keep existing recovery behavior.
            return true;
        }
    }

    private static void TryDelete(ILauncherUpdateFileOperations files, string path)
    {
        try
        {
            files.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A confirmed update must remain launchable even when stale transaction files cannot be pruned yet.
        }
    }

    private static bool IsConfirmed(
        ILauncherUpdateFileOperations files,
        LauncherUpdateTransaction transaction)
    {
        if (transaction.Phase == LauncherUpdateTransactionPhase.Confirmed)
            return true;
        if (!files.Exists(transaction.ConfirmationPath))
            return false;
        try
        {
            return string.Equals(
                files.ReadAllText(transaction.ConfirmationPath).Trim(),
                transaction.TransactionId,
                StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryGetConfirmationId(string[] args, out string confirmationId)
    {
        confirmationId = string.Empty;
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (!string.Equals(args[i], ConfirmationArgument, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!Guid.TryParseExact(args[i + 1], "N", out _))
                return false;
            confirmationId = args[i + 1];
            return true;
        }

        return false;
    }
}
