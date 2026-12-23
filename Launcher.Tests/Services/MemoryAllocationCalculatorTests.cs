/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using Launcher.Application.Services;
using Launcher.Domain.Models;

namespace Launcher.Tests.Services;

public sealed class MemoryAllocationCalculatorTests
{
    private const long BytesPerGb = 1024L * 1024L * 1024L;

    [Theory]
    [InlineData(8, 4, LoaderKind.Vanilla, 0, 3072)]
    [InlineData(8, 4, LoaderKind.Fabric, 80, 3072)]
    [InlineData(16, 10, LoaderKind.Vanilla, 0, 4096)]
    [InlineData(16, 10, LoaderKind.Fabric, -5, 4096)]
    [InlineData(16, 10, LoaderKind.Fabric, 50, 5120)]
    [InlineData(16, 10, LoaderKind.Fabric, 150, 6656)]
    [InlineData(16, 10, LoaderKind.Forge, 400, 9216)]
    [InlineData(16, 12, LoaderKind.Forge, 400, 9728)]
    [InlineData(24, 16, LoaderKind.Forge, 400, 11264)]
    [InlineData(32, 20, LoaderKind.Vanilla, 0, 4096)]
    [InlineData(32, 20, LoaderKind.Fabric, 10, 4608)]
    [InlineData(32, 20, LoaderKind.Fabric, 150, 8704)]
    [InlineData(32, 20, LoaderKind.Forge, 300, 11264)]
    [InlineData(32, 20, LoaderKind.Forge, 400, 12288)]
    [InlineData(32, 24, LoaderKind.Forge, 400, 12800)]
    [InlineData(32, 20, LoaderKind.Forge, 600, 14336)]
    [InlineData(32, 3, LoaderKind.Forge, 400, 2048)]
    [InlineData(48, 32, LoaderKind.Forge, 400, 13824)]
    [InlineData(64, 48, LoaderKind.Vanilla, 0, 4096)]
    [InlineData(64, 48, LoaderKind.Fabric, 10, 4608)]
    [InlineData(64, 48, LoaderKind.Forge, 400, 14336)]
    [InlineData(64, 48, LoaderKind.Forge, 600, 16384)]
    [InlineData(2, 1, LoaderKind.Vanilla, 0, 1024)]
    public void CalculateAutomaticMemoryMbReturnsExpectedAllocation(
        int totalGb,
        int availableGb,
        LoaderKind loader,
        int enabledModCount,
        int expectedMb)
    {
        var snapshot = new SystemMemorySnapshot(totalGb * BytesPerGb, availableGb * BytesPerGb);

        var actualMb = MemoryAllocationCalculator.CalculateAutomaticMemoryMb(snapshot, loader, enabledModCount);

        Assert.Equal(expectedMb, actualMb);
    }

    [Fact]
    public void CalculateAutomaticMemoryMbHandlesExtremeModCountAndNonAlignedSafetyLimit()
    {
        var highSnapshot = new SystemMemorySnapshot(64 * BytesPerGb, 48 * BytesPerGb);
        Assert.Equal(
            MemoryAllocationCalculator.AutomaticMaximumMemoryMb,
            MemoryAllocationCalculator.CalculateAutomaticMemoryMb(highSnapshot, LoaderKind.Forge, int.MaxValue));

        // 10200 MB available -> 9176 MB safety cap (not a multiple of 512 MB); rounded target 9216 MB is clamped down.
        const int availableMb = 10200;
        var oddSnapshot = new SystemMemorySnapshot(16 * BytesPerGb, availableMb * 1024L * 1024L);
        var safetyMaxMb = MemoryAllocationCalculator.CalculateAutomaticSafetyMaximumMb(16 * 1024, availableMb);
        var actualMb = MemoryAllocationCalculator.CalculateAutomaticMemoryMb(oddSnapshot, LoaderKind.Forge, 400);

        Assert.True(actualMb <= safetyMaxMb);
        Assert.Equal(safetyMaxMb, actualMb);
    }

    [Fact]
    public void CalculateAutomaticMemoryMbIsMonotonicAcrossModCountAndAvailableMemory()
    {
        var machine = new SystemMemorySnapshot(32 * BytesPerGb, 20 * BytesPerGb);
        var previous = 0;
        foreach (var modCount in new[] { 0, 1, 20, 80, 150, 200, 300, 400, 600, 1000 })
        {
            var current = MemoryAllocationCalculator.CalculateAutomaticMemoryMb(machine, LoaderKind.NeoForge, modCount);
            Assert.True(current >= previous, $"Allocation decreased when mod count increased to {modCount}.");
            previous = current;
        }

        previous = 0;
        foreach (var availableGb in new[] { 2, 4, 8, 12, 16, 20, 24, 30 })
        {
            var snapshot = new SystemMemorySnapshot(32 * BytesPerGb, availableGb * BytesPerGb);
            var current = MemoryAllocationCalculator.CalculateAutomaticMemoryMb(snapshot, LoaderKind.NeoForge, 400);
            Assert.True(current >= previous, $"Allocation decreased when available memory increased to {availableGb} GB.");
            previous = current;
        }
    }
}
