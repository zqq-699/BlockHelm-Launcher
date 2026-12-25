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
        var lease = activity.EnterLaunch(instance.InstanceDirectory);
        try
        {
            var session = await inner.LaunchAsync(instance, account, settings, progress, options, cancellationToken).ConfigureAwait(false);
            _ = session.ExitTask.ContinueWith(
                _ => lease.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            if (instanceService is null)
                return session;

            var launchStartedAt = Stopwatch.GetTimestamp();
            await RecordLaunchSafelyAsync(instance).ConfigureAwait(false);
            var trackedExitTask = TrackSessionExitAsync(instance, session.ExitTask, launchStartedAt);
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
        Task<LaunchExitResult> innerExitTask,
        long launchStartedAt)
    {
        var exitResult = await innerExitTask.ConfigureAwait(false);
        var elapsed = exitResult.Runtime is { TotalSeconds: > 0 } runtime
            ? runtime
            : Stopwatch.GetElapsedTime(launchStartedAt);
        await RecordPlayTimeSafelyAsync(instance, elapsed).ConfigureAwait(false);
        return exitResult;
    }

    private async Task RecordLaunchSafelyAsync(GameInstance instance)
    {
        if (instanceService is null)
            return;

        try
        {
            await instanceService.RecordInstanceLaunchAsync(instance, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Failed to record instance launch count. InstanceDirectory={InstanceDirectory}",
                instance.InstanceDirectory);
        }
    }

    private async Task RecordPlayTimeSafelyAsync(GameInstance instance, TimeSpan elapsed)
    {
        if (instanceService is null || elapsed < TimeSpan.FromSeconds(1))
            return;

        try
        {
            await instanceService.RecordInstancePlayTimeAsync(instance, elapsed, CancellationToken.None).ConfigureAwait(false);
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
