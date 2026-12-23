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

using System.Net;
using System.Net.Http;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Network;

/// <summary>
/// 进程级动态系统代理转发器。安装到 <see cref="HttpClient.DefaultProxy"/> 后，
/// 所有未显式指定 <c>Proxy</c> 且 <c>UseProxy = true</c> 的自有及第三方 <see cref="HttpClient"/>
/// 都会在每次请求时通过本实例读取最新代理快照，从而绕过 .NET 8 的静态系统代理冻结。
/// </summary>
public sealed class DynamicSystemWebProxy : IWebProxy, IDisposable
{
    internal static readonly TimeSpan DefaultAutoDetectFailureCooldown = TimeSpan.FromMinutes(3);

    private static readonly object InstallGate = new();
    private static bool defaultProxyInstalled;

    public static DynamicSystemWebProxy Shared { get; } = new();

    private readonly ISystemProxyConfigurationSource configurationSource;
    private readonly IWinHttpProxyResolver proxyResolver;
    private readonly TimeProvider clock;
    private readonly TimeSpan autoDetectFailureCooldown;
    private readonly bool ownsResolver;
    private readonly object refreshGate = new();
    private readonly ICredentials fallbackCredentials;

    private volatile ProxySnapshot currentSnapshot;
    private volatile ICredentials? explicitCredentials;
    private volatile ILogger? logger;
    private long pendingRefreshVersion;
    private long completedRefreshVersion;
    private long configurationVersion;
    private bool disposed;

    public DynamicSystemWebProxy()
        : this(new WinHttpSystemProxyReader(), ownsResolver: true)
    {
    }

    private DynamicSystemWebProxy(WinHttpSystemProxyReader reader, bool ownsResolver)
        : this(reader, reader, TimeProvider.System, DefaultAutoDetectFailureCooldown, ownsResolver)
    {
    }

    internal DynamicSystemWebProxy(
        ISystemProxyConfigurationSource configurationSource,
        IWinHttpProxyResolver proxyResolver,
        TimeProvider? clock = null,
        TimeSpan? autoDetectFailureCooldown = null,
        bool ownsResolver = false)
    {
        this.configurationSource = configurationSource ?? throw new ArgumentNullException(nameof(configurationSource));
        this.proxyResolver = proxyResolver ?? throw new ArgumentNullException(nameof(proxyResolver));
        this.clock = clock ?? TimeProvider.System;
        this.autoDetectFailureCooldown = autoDetectFailureCooldown is { } cooldown && cooldown >= TimeSpan.Zero
            ? cooldown
            : DefaultAutoDetectFailureCooldown;
        this.ownsResolver = ownsResolver;
        fallbackCredentials = new SnapshotProxyCredentials(this);
        currentSnapshot = CreateSnapshot(this.configurationSource.ReadConfiguration());
    }

    /// <summary>
    /// 在进程发起任何 HTTP 请求前将动态系统代理注册为 <see cref="HttpClient.DefaultProxy"/>。
    /// </summary>
    public static void InstallAsDefaultProxy()
    {
        lock (InstallGate)
        {
            if (defaultProxyInstalled)
                return;

            HttpClient.DefaultProxy = Shared;
            defaultProxyInstalled = true;
        }
    }

    public ICredentials? Credentials
    {
        get => explicitCredentials ?? fallbackCredentials;
        set => explicitCredentials = value;
    }

    internal long ConfigurationVersion => Volatile.Read(ref configurationVersion);

    internal SystemProxyConfiguration CurrentConfiguration => currentSnapshot.RuleSet.Configuration;

    internal void AttachLogger(ILogger? attachedLogger)
    {
        logger = attachedLogger;
    }

    internal void MarkRefreshPending()
    {
        Interlocked.Increment(ref pendingRefreshVersion);
    }

    /// <summary>
    /// 立即重新读取系统代理配置。若配置有变化则原子替换不可变快照并递增版本号；
    /// 若配置未变化，默认保留当前快照的 WPAD 失败冷却状态，仅在 <paramref name="resetAutoDetectCooldown"/> 为真时重置冷却。
    /// </summary>
    internal bool Refresh(string reason, bool resetAutoDetectCooldown = false)
    {
        lock (refreshGate)
        {
            var latestPending = Volatile.Read(ref pendingRefreshVersion);
            var changed = RefreshLocked(reason, resetAutoDetectCooldown);
            Volatile.Write(ref completedRefreshVersion, latestPending);
            return changed;
        }
    }

    private bool RefreshLocked(string reason, bool resetAutoDetectCooldown)
    {
        var nextConfig = configurationSource.ReadConfiguration();
        var previousSnapshot = currentSnapshot;
        var previousConfig = previousSnapshot.RuleSet.Configuration;
        var changed = !previousConfig.Equals(nextConfig);

        if (changed)
        {
            currentSnapshot = CreateSnapshot(nextConfig);
            var version = Interlocked.Increment(ref configurationVersion);
            logger?.LogInformation(
                "System proxy configuration changed. Reason={Reason} Version={Version} Summary={Summary}",
                reason,
                version,
                nextConfig.CreateSafeDiagnosticSummary());
        }
        else
        {
            if (resetAutoDetectCooldown)
                previousSnapshot.ClearAutoDetectFailure();

            logger?.LogDebug(
                "System proxy configuration refreshed without change. Reason={Reason} ResetAutoDetectCooldown={ResetAutoDetectCooldown} Summary={Summary}",
                reason,
                resetAutoDetectCooldown,
                nextConfig.CreateSafeDiagnosticSummary());
        }

        return changed;
    }

    public bool IsBypassed(Uri host)
    {
        ArgumentNullException.ThrowIfNull(host);
        EnsureUpToDate();
        return currentSnapshot.RuleSet.IsStaticBypassed(host);
    }

    public Uri? GetProxy(Uri destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        EnsureUpToDate();

        var snapshot = currentSnapshot;
        var rules = snapshot.RuleSet;

        if (rules.UsesEnvironmentProxy)
            return rules.ResolveStaticProxy(destination)?.Uri;

        if (rules.IsDirectOnly)
            return null;

        if (rules.UsesPac)
        {
            var pacResult = proxyResolver.ResolvePac(rules.Configuration.AutoConfigUrl!, destination);
            if (pacResult.Status == WinHttpProxyResolveStatus.ProxyFound)
                return pacResult.ProxyUri;
            if (pacResult.Status == WinHttpProxyResolveStatus.Direct)
                return null;

            // PAC 脚本不可用时，若同时配置了手动代理则回退到手动代理。
            return rules.ResolveStaticProxy(destination)?.Uri;
        }

        if (rules.UsesManualProxy)
            return rules.ResolveStaticProxy(destination)?.Uri;

        if (rules.UsesAutoDetectOnly)
            return ResolveAutoDetectWithCooldown(snapshot, destination);

        return null;
    }

    private Uri? ResolveAutoDetectWithCooldown(ProxySnapshot snapshot, Uri destination)
    {
        if (snapshot.IsAutoDetectInCooldown(clock.GetUtcNow(), autoDetectFailureCooldown))
            return null;

        lock (snapshot.AutoDetectGate)
        {
            if (snapshot.IsAutoDetectInCooldown(clock.GetUtcNow(), autoDetectFailureCooldown))
                return null;

            var result = proxyResolver.ResolveAutoDetect(destination);
            if (result.Status == WinHttpProxyResolveStatus.ProxyFound)
            {
                snapshot.ClearAutoDetectFailure();
                return result.ProxyUri;
            }

            if (result.Status == WinHttpProxyResolveStatus.Failed)
            {
                snapshot.RecordAutoDetectFailure(clock.GetUtcNow());
            }

            return null;
        }
    }

    private void EnsureUpToDate()
    {
        var targetVersion = Volatile.Read(ref pendingRefreshVersion);
        if (Volatile.Read(ref completedRefreshVersion) < targetVersion)
            RefreshIfPending("BackgroundChangeDetected", targetVersion);
    }

    private void RefreshIfPending(string reason, long targetVersion)
    {
        lock (refreshGate)
        {
            if (Volatile.Read(ref completedRefreshVersion) >= targetVersion)
                return;

            var latestPending = Volatile.Read(ref pendingRefreshVersion);
            RefreshLocked(reason, resetAutoDetectCooldown: false);
            Volatile.Write(ref completedRefreshVersion, latestPending);
        }
    }

    private NetworkCredential? TryResolveEmbeddedCredentials(Uri uri)
    {
        return currentSnapshot.RuleSet.TryGetCredentialsForProxy(uri);
    }

    private static ProxySnapshot CreateSnapshot(SystemProxyConfiguration configuration) =>
        new(new SystemProxyRuleSet(configuration));

    public void Dispose()
    {
        lock (refreshGate)
        {
            if (disposed)
                return;

            disposed = true;
        }

        if (ownsResolver)
            proxyResolver.Dispose();
    }

    private sealed class ProxySnapshot(SystemProxyRuleSet ruleSet)
    {
        private long lastAutoDetectFailureUtcTicks;

        public object AutoDetectGate { get; } = new();

        public SystemProxyRuleSet RuleSet { get; } = ruleSet;

        public bool IsAutoDetectInCooldown(DateTimeOffset now, TimeSpan cooldown)
        {
            if (cooldown <= TimeSpan.Zero)
                return false;

            var failedAtTicks = Volatile.Read(ref lastAutoDetectFailureUtcTicks);
            if (failedAtTicks == 0)
                return false;

            return now.UtcTicks - failedAtTicks < cooldown.Ticks;
        }

        public void RecordAutoDetectFailure(DateTimeOffset now)
        {
            Volatile.Write(ref lastAutoDetectFailureUtcTicks, now.UtcTicks);
        }

        public void ClearAutoDetectFailure()
        {
            Volatile.Write(ref lastAutoDetectFailureUtcTicks, 0);
        }
    }

    private sealed class SnapshotProxyCredentials(DynamicSystemWebProxy owner) : ICredentials
    {
        public NetworkCredential? GetCredential(Uri uri, string authType) =>
            owner.TryResolveEmbeddedCredentials(uri);
    }
}
