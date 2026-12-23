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

using System.Net.NetworkInformation;
using Launcher.Application.Services;
using Launcher.Infrastructure.Minecraft;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Infrastructure.Network;

/// <summary>
/// 协调系统代理热刷新、后台注册表/网络地址变化监听、下载源与连接缓存失效及认证客户端代次轮转。
/// </summary>
internal sealed class NetworkEnvironmentRefreshService : INetworkEnvironmentRefreshService, IDisposable
{
    private readonly DynamicSystemWebProxy proxy;
    private readonly ISystemProxyChangeMonitor? proxyChangeMonitor;
    private readonly Action invalidateDownloadSource;
    private readonly Action clearHappyEyeballsCache;
    private readonly Func<long> rotateAuthHttpClient;
    private readonly ILogger<NetworkEnvironmentRefreshService> logger;
    private readonly bool observeNetworkAddressChanges;
    private readonly object syncGate = new();

    private long lastAppliedProxyVersion;
    private int networkAddressChangedPending;
    private bool disposed;

    public NetworkEnvironmentRefreshService(
        DynamicSystemWebProxy proxy,
        ISystemProxyChangeMonitor proxyChangeMonitor,
        AutomaticDownloadSourceSelector downloadSourceSelector,
        AuthHttpClientProvider authHttpClientProvider,
        ILogger<NetworkEnvironmentRefreshService>? logger = null)
        : this(
            proxy,
            proxyChangeMonitor,
            downloadSourceSelector.Invalidate,
            HappyEyeballsConnector.Shared.ClearCache,
            authHttpClientProvider.Rotate,
            observeNetworkAddressChanges: true,
            logger: logger)
    {
    }

    internal NetworkEnvironmentRefreshService(
        DynamicSystemWebProxy proxy,
        ISystemProxyChangeMonitor? proxyChangeMonitor,
        Action invalidateDownloadSource,
        Action clearHappyEyeballsCache,
        Func<long> rotateAuthHttpClient,
        bool observeNetworkAddressChanges = false,
        ILogger<NetworkEnvironmentRefreshService>? logger = null)
    {
        this.proxy = proxy ?? throw new ArgumentNullException(nameof(proxy));
        this.proxyChangeMonitor = proxyChangeMonitor;
        this.invalidateDownloadSource = invalidateDownloadSource ?? throw new ArgumentNullException(nameof(invalidateDownloadSource));
        this.clearHappyEyeballsCache = clearHappyEyeballsCache ?? throw new ArgumentNullException(nameof(clearHappyEyeballsCache));
        this.rotateAuthHttpClient = rotateAuthHttpClient ?? throw new ArgumentNullException(nameof(rotateAuthHttpClient));
        this.observeNetworkAddressChanges = observeNetworkAddressChanges;
        this.logger = logger ?? NullLogger<NetworkEnvironmentRefreshService>.Instance;

        this.proxy.AttachLogger(this.logger);
        lastAppliedProxyVersion = this.proxy.ConfigurationVersion;

        this.proxyChangeMonitor?.Start(OnSystemProxyRegistryChanged);
        if (this.observeNetworkAddressChanges)
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
    }

    public bool Refresh(string reason)
    {
        var effectiveReason = string.IsNullOrWhiteSpace(reason) ? "Manual" : reason;

        lock (syncGate)
        {
            if (disposed)
                return false;

            var addressChanged = Interlocked.Exchange(ref networkAddressChangedPending, 0) != 0;
            var proxyChangedNow = proxy.Refresh(effectiveReason, resetAutoDetectCooldown: addressChanged);
            var currentProxyVersion = proxy.ConfigurationVersion;
            var proxyChangedSinceLastSync = proxyChangedNow || currentProxyVersion != lastAppliedProxyVersion;

            if (!proxyChangedSinceLastSync && !addressChanged)
                return false;

            lastAppliedProxyVersion = currentProxyVersion;
            invalidateDownloadSource();
            clearHappyEyeballsCache();
            var nextAuthGeneration = rotateAuthHttpClient();

            logger.LogInformation(
                "Network environment refreshed. Reason={Reason} ProxyChanged={ProxyChanged} NetworkAddressChanged={NetworkAddressChanged} ProxyVersion={ProxyVersion} AuthClientGeneration={AuthClientGeneration}",
                effectiveReason,
                proxyChangedSinceLastSync,
                addressChanged,
                currentProxyVersion,
                nextAuthGeneration);
            return true;
        }
    }

    private void OnSystemProxyRegistryChanged()
    {
        if (Volatile.Read(ref disposed))
            return;

        proxy.Refresh("WindowsRegistryChanged");
        lock (syncGate)
        {
            if (disposed)
                return;

            var version = proxy.ConfigurationVersion;
            if (version != lastAppliedProxyVersion)
            {
                lastAppliedProxyVersion = version;
                invalidateDownloadSource();
                clearHappyEyeballsCache();
                var nextAuthGeneration = rotateAuthHttpClient();
                logger.LogInformation(
                    "Background system proxy change applied. ProxyVersion={ProxyVersion} AuthClientGeneration={AuthClientGeneration}",
                    version,
                    nextAuthGeneration);
            }
        }
    }

    internal void NotifyNetworkAddressChangedForTesting() => OnNetworkAddressChanged(null, EventArgs.Empty);

    private void OnNetworkAddressChanged(object? sender, EventArgs args)
    {
        if (Volatile.Read(ref disposed))
            return;

        Interlocked.Exchange(ref networkAddressChangedPending, 1);
        proxy.MarkRefreshPending();
        logger.LogDebug("Network address change observed; next refresh will rotate auth client and clear cached routes.");
    }

    public void Dispose()
    {
        lock (syncGate)
        {
            if (disposed)
                return;

            disposed = true;
        }

        if (observeNetworkAddressChanges)
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;

        proxyChangeMonitor?.Dispose();
    }
}
