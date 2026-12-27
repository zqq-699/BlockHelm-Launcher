/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

namespace Launcher.App.ViewModels.Resources;

public sealed class ResourcesModpackNameConfirmationRequestedEventArgs(
    string sourceDisplayName,
    string defaultInstanceName,
    CancellationToken cancellationToken = default) : EventArgs
{
    public string SourceDisplayName { get; } = sourceDisplayName;

    public string DefaultInstanceName { get; } = defaultInstanceName;

    public CancellationToken CancellationToken { get; } = cancellationToken;

    public Task<string?>? ConfirmationTask { get; set; }

    public Func<string, IDisposable>? ReservePendingInstanceName { get; set; }
}
