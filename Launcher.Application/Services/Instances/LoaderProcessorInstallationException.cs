/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

namespace Launcher.Application.Services;

public sealed class LoaderProcessorInstallationException(int processorIndex, Exception innerException)
    : Exception("A loader installation processor failed.", innerException)
{
    public int ProcessorIndex { get; } = processorIndex;
}
