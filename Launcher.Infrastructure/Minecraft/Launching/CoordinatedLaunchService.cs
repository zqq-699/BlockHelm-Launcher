/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Diagnostics;
using Launcher.Application.Accounts;
using Launcher.Application.Services;
using Launcher.Domain.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Infrastructure.Minecraft;

internal sealed class CoordinatedLaunchService(
    ILaunchService inner,
    InstanceActivityCoordinator activity,
    IGameInstanceService? instanceService = null,
    ILogger<CoordinatedLaunchService>? logger = null) : ILaunchService
{
    private readonly ILogger<CoordinatedLaunchService> logger = logger ?? NullLogger<CoordinatedLaunchService>.Instance;

    public async Task<GameLaunchSession> LaunchAsync(GameInstance instance, LauncherAccount account, LauncherSettings settings,
        IProgress<LauncherProgress>? progress, LaunchRequestOptions? options = null, CancellationToken cancellationToken = default)
    {
        var launchMinecraftDirectory = settings.MinecraftDirectory;
        var lease = activity.EnterLaunch(instance.InstanceDirectory);
        try
        {
            var session = await inner.LaunchAsync(instance, account, settings, progress, options, cancellationToken).ConfigureAwait(false);
            if (instanceService is null)
            {
                _ = session.ExitTask.ContinueWith(
                    _ => lease.Dispose(),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return session;
            }

            var launchStartedAt = Stopwatch.GetTimestamp();
            await RecordLaunchSafelyAsync(instance, launchMinecraftDirectory).ConfigureAwait(false);
            var trackedExitTask = TrackSessionExitAsync(instance, launchMinecraftDirectory, session.ExitTask, launchStartedAt, lease);
            return new GameLaunchSession(
                session.InstanceDirectory,
                session.InstanceName,
                trackedExitTask,
                session.Warnings);
        }
        catch { lease.Dispose(); throw; }
    }

    private async Task<LaunchExitResult> TrackSessionExitAsync(
        GameInstance instance,
        string? minecraftDirectory,
        Task<LaunchExitResult> innerExitTask,
        long launchStartedAt,
        IDisposable lease)
    {
        try
        {
            var exitResult = await innerExitTask.ConfigureAwait(false);
            var elapsed = exitResult.Runtime is { TotalSeconds: > 0 } runtime
                ? runtime
                : Stopwatch.GetElapsedTime(launchStartedAt);
            await RecordPlayTimeSafelyAsync(instance, minecraftDirectory, elapsed).ConfigureAwait(false);
            return exitResult;
        }
        finally
        {
            lease.Dispose();
        }
    }

    private async Task RecordLaunchSafelyAsync(GameInstance instance, string? minecraftDirectory)
    {
        if (instanceService is null)
            return;

        try
        {
            await instanceService.RecordInstanceLaunchAsync(instance, CancellationToken.None, minecraftDirectory)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Failed to record instance launch count. InstanceDirectory={InstanceDirectory}",
                instance.InstanceDirectory);
        }
    }

    private async Task RecordPlayTimeSafelyAsync(GameInstance instance, string? minecraftDirectory, TimeSpan elapsed)
    {
        if (instanceService is null || elapsed < TimeSpan.FromSeconds(1))
            return;

        try
        {
            await instanceService.RecordInstancePlayTimeAsync(instance, elapsed, CancellationToken.None, minecraftDirectory)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Failed to record instance playtime. InstanceDirectory={InstanceDirectory}",
                instance.InstanceDirectory);
        }
    }
}
