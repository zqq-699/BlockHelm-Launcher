/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Net;
using System.Net.Http;
using System.Text;
using CmlLib.Core.ProcessBuilder;
using Launcher.Application.Accounts;
using Launcher.Application.DependencyInjection;
using Launcher.Application.Services;
using Launcher.Domain.Models;
using Launcher.Infrastructure.Accounts;
using Launcher.Infrastructure.DependencyInjection;
using Launcher.Infrastructure.Minecraft;
using Launcher.Infrastructure.Network;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Tests.Infrastructure.Network;

public sealed class NetworkEnvironmentRefreshServiceTests : TestTempDirectory
{
    [Fact]
    public async Task RefreshInvalidatesDownloadSourceClearsHappyEyeballsAndRotatesAuthClientOnChange()
    {
        var source = new MutableConfigSource(CreateManualConfig("127.0.0.1:7890"));
        var resolver = new NoOpResolver();
        using var proxy = new DynamicSystemWebProxy(source, resolver);
        var monitor = new FakeChangeMonitor();
        var authClientProvider = new AuthHttpClientProvider();
        var initialAuthClient = authClientProvider.GetClient();

        // 1. 准备真实的 AutomaticDownloadSourceSelector 缓存
        var probeCount = 0;
        using var selectorClient = new HttpClient(new StubHandler(_ =>
        {
            Interlocked.Increment(ref probeCount);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("loc=US\n", Encoding.UTF8)
            };
        }));
        using var selector = new AutomaticDownloadSourceSelector(selectorClient, systemRegion: () => null);
        _ = await selector.SelectAsync(NullLogger.Instance, CancellationToken.None);
        var probesAfterInitial = probeCount;

        // 2. 准备真实的 HappyEyeballsConnector 缓存（记住偏好 IP）
        var ipv4First = IPAddress.Parse("203.0.113.10");
        var ipv4Second = IPAddress.Parse("203.0.113.20");
        var connector = new HappyEyeballsConnector(
            resolveAddressesAsync: (_, _) => Task.FromResult(new[] { ipv4First, ipv4Second }),
            connectAddressAsync: (addr, _, _) =>
            {
                if (addr.Equals(ipv4First))
                    throw new InvalidOperationException("first fails");
                return Task.FromResult<Stream>(new MemoryStream());
            },
            attemptDelay: TimeSpan.Zero);
        await using (await connector.ConnectAsync(new DnsEndPoint("example.test", 443), CancellationToken.None))
        {
        }
        Assert.Equal(ipv4Second, connector.OrderCandidates("example.test", 443, [ipv4First, ipv4Second])[0]);

        using var service = new NetworkEnvironmentRefreshService(
            proxy,
            monitor,
            selector.Invalidate,
            connector.ClearCache,
            authClientProvider.Rotate,
            observeNetworkAddressChanges: false);

        // 配置未变更时，不触发缓存失效或客户端轮转。
        Assert.False(service.Refresh("NoChange"));
        Assert.Equal(1, authClientProvider.Generation);
        Assert.Same(initialAuthClient, authClientProvider.GetClient());

        // 模拟关闭代理并调用主动刷新。
        source.Current = SystemProxyConfiguration.Direct;
        Assert.True(service.Refresh("GameLaunch"));

        Assert.Equal(2, authClientProvider.Generation);
        var rotatedClient = authClientProvider.GetClient();
        Assert.NotSame(initialAuthClient, rotatedClient);
        // 清理 HappyEyeballs 缓存后恢复默认 DNS 顺序。
        Assert.Equal(ipv4First, connector.OrderCandidates("example.test", 443, [ipv4First, ipv4Second])[0]);
        // 下载源缓存已失效，再次查询会重新探测。
        _ = await selector.SelectAsync(NullLogger.Instance, CancellationToken.None);
        Assert.True(probeCount > probesAfterInitial);
    }

    [Fact]
    public void BackgroundRegistryAndNetworkAddressEventsTriggerExpectedRotations()
    {
        var source = new MutableConfigSource(SystemProxyConfiguration.Direct);
        var resolver = new NoOpResolver();
        using var proxy = new DynamicSystemWebProxy(source, resolver);
        var monitor = new FakeChangeMonitor();
        var authClientProvider = new AuthHttpClientProvider();
        var invalidations = 0;
        var cacheClears = 0;

        using var service = new NetworkEnvironmentRefreshService(
            proxy,
            monitor,
            () => invalidations++,
            () => cacheClears++,
            authClientProvider.Rotate,
            observeNetworkAddressChanges: false);

        // 1. 后台注册表变更直接生效并轮转认证客户端。
        source.Current = CreateManualConfig("127.0.0.1:10809");
        monitor.TriggerChange();

        Assert.Equal(1, invalidations);
        Assert.Equal(1, cacheClears);
        Assert.Equal(2, authClientProvider.Generation);

        // 2. 模拟 TUN/VPN 网络地址变更（系统代理配置本身不变），下一次启动刷新会轮转认证客户端以避开死连接。
        service.NotifyNetworkAddressChangedForTesting();
        Assert.True(service.Refresh("GameLaunch"));
        Assert.Equal(2, invalidations);
        Assert.Equal(2, cacheClears);
        Assert.Equal(3, authClientProvider.Generation);
    }

    [Fact]
    public void RegistryCallbackStillInvalidatesCachesAndRotatesAuthClientAfterConcurrentEnsureUpToDate()
    {
        var source = new MutableConfigSource(SystemProxyConfiguration.Direct);
        var resolver = new NoOpResolver();
        using var proxy = new DynamicSystemWebProxy(source, resolver);
        var monitor = new FakeChangeMonitor();
        var authClientProvider = new AuthHttpClientProvider();
        var invalidations = 0;
        var cacheClears = 0;

        using var service = new NetworkEnvironmentRefreshService(
            proxy,
            monitor,
            () => invalidations++,
            () => cacheClears++,
            authClientProvider.Rotate,
            observeNetworkAddressChanges: false);

        // 模拟并发 HTTP 请求通过 EnsureUpToDate() 抢先刷新了代理配置。
        source.Current = CreateManualConfig("127.0.0.1:7890");
        proxy.MarkRefreshPending();
        Assert.Equal(
            new Uri("http://127.0.0.1:7890/"),
            proxy.GetProxy(new Uri("https://api.minecraftservices.com/")));
        Assert.Equal(0, invalidations);
        Assert.Equal(1, authClientProvider.Generation);

        // 注册表回调稍后到达：即使 proxy.Refresh 返回 false，也必须依据版本号变化完成缓存失效与轮转。
        monitor.TriggerChange();

        Assert.Equal(1, invalidations);
        Assert.Equal(1, cacheClears);
        Assert.Equal(2, authClientProvider.Generation);
    }

    [Fact]
    public async Task LaunchServiceRefreshesNetworkEnvironmentBeforeIntegrityCheckAndAccountSession()
    {
        var order = new List<string>();
        var settings = new LauncherSettings { MinecraftDirectory = Path.Combine(TempRoot, ".minecraft") };
        var instance = new GameInstance
        {
            Name = "1.20.1",
            MinecraftVersion = "1.20.1",
            VersionName = "1.20.1",
            InstanceDirectory = Path.Combine(settings.MinecraftDirectory, "versions", "1.20.1"),
            Loader = LoaderKind.Vanilla,
            MemoryMb = 2048
        };
        Directory.CreateDirectory(instance.InstanceDirectory);

        var refreshService = new RecordingRefreshService(() => order.Add("Refresh"));
        var integrityService = new RecordingIntegrityService(() => order.Add("Integrity"));
        var accountSession = new RecordingAccountSession(() => order.Add("AccountSession"));

        var launchService = new LaunchService(
            accountSession,
            integrityService,
            new FailingAfterSessionLauncherFactory(),
            new NoOpCrashMonitor(),
            networkEnvironmentRefreshService: refreshService);

        var account = new LauncherAccount
        {
            Id = "ms-1",
            DisplayName = "Steve",
            Uuid = "00000000-0000-0000-0000-000000000002",
            Kind = LauncherAccountKind.Microsoft
        };

        await Assert.ThrowsAsync<LaunchFailedException>(() =>
            launchService.LaunchAsync(instance, account, settings, progress: null));

        Assert.Equal(["Refresh", "Integrity", "AccountSession"], order);
        Assert.Equal(["GameLaunch"], refreshService.Reasons);
    }

    [Fact]
    public void InfrastructureDependencyInjectionResolvesNetworkRefreshLaunchAndAuthServices()
    {
        var services = new ServiceCollection();
        services.AddLauncherApplication();
        services.AddLauncherInfrastructure();

        // 隔离测试容器对全局 DynamicSystemWebProxy.Shared 与真实 HKCU 注册表监听的副作用，
        // 同时保留真实 AutomaticDownloadSourceSelector.Shared 注册以验证容器释放不会误释放该进程级单例。
        using var isolatedProxy = new DynamicSystemWebProxy(
            new MutableConfigSource(SystemProxyConfiguration.Direct),
            new NoOpResolver());
        services.AddSingleton(isolatedProxy);
        services.AddSingleton<ISystemProxyChangeMonitor>(new FakeChangeMonitor());

        using (var provider = services.BuildServiceProvider())
        {
            var downloadSourceSelector = provider.GetRequiredService<AutomaticDownloadSourceSelector>();
            var refresh = provider.GetRequiredService<INetworkEnvironmentRefreshService>();
            var authProvider = provider.GetRequiredService<MicrosoftAuthProvider>();
            var launchService = provider.GetRequiredService<LaunchService>();

            Assert.Same(AutomaticDownloadSourceSelector.Shared, downloadSourceSelector);
            Assert.NotNull(refresh);
            Assert.NotNull(authProvider);
            Assert.NotNull(launchService);
        }

        // B1 回归断言：DI 容器释放后，进程级单例 AutomaticDownloadSourceSelector.Shared 必须保持未释放可用状态。
        Assert.False(AutomaticDownloadSourceSelector.Shared.IsDisposed);
    }

    private static SystemProxyConfiguration CreateManualConfig(string manualProxy) => new(
        null, null, null, null, false, null, manualProxy, null);

    private sealed class MutableConfigSource(SystemProxyConfiguration initial) : ISystemProxyConfigurationSource
    {
        public SystemProxyConfiguration Current { get; set; } = initial;
        public SystemProxyConfiguration ReadConfiguration() => Current;
    }

    private sealed class NoOpResolver : IWinHttpProxyResolver
    {
        public WinHttpProxyResolveResult ResolvePac(string autoConfigUrl, Uri destination) =>
            new(WinHttpProxyResolveStatus.Direct, null);
        public WinHttpProxyResolveResult ResolveAutoDetect(Uri destination) =>
            new(WinHttpProxyResolveStatus.Direct, null);
        public void Dispose() { }
    }

    private sealed class FakeChangeMonitor : ISystemProxyChangeMonitor
    {
        private Action? callback;
        public void Start(Action onChanged) => callback = onChanged;
        public void TriggerChange() => callback?.Invoke();
        public void Dispose() { }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class RecordingRefreshService(Action onRefresh) : INetworkEnvironmentRefreshService
    {
        public List<string> Reasons { get; } = [];
        public bool Refresh(string reason)
        {
            Reasons.Add(reason);
            onRefresh();
            return true;
        }
    }

    private sealed class RecordingIntegrityService(Action onValidate) : IGameFileIntegrityService
    {
        public Task<GameFileRepairResult> ValidateAndRepairAsync(
            GameFileIntegrityRequest request,
            GameFileRepairOptions options,
            IProgress<LauncherProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            onValidate();
            return Task.FromResult(GameFileRepairResult.Empty);
        }

        public Task<GameFileRepairResult> ValidateFinalLaunchCommandAsync(
            GameFileIntegrityRequest request,
            System.Diagnostics.ProcessStartInfo startInfo,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(GameFileRepairResult.Empty);
    }

    private sealed class RecordingAccountSession(Action onCreate) : ILaunchAccountSessionService
    {
        public Task<LaunchAccountSession> CreateSessionAsync(LauncherAccount account, CancellationToken cancellationToken = default)
        {
            onCreate();
            return Task.FromResult(new LaunchAccountSession(account.DisplayName, "token", "00000000000000000000000000000002", IsOffline: false));
        }
    }

    private sealed class FailingAfterSessionLauncherFactory : ILaunchGameLauncherFactory
    {
        public ILaunchGameLauncher Create(string minecraftDirectory, IProgress<LauncherProgress>? progress, int downloadSpeedLimitMbPerSecond = 0) =>
            new FailingLauncher();

        private sealed class FailingLauncher : ILaunchGameLauncher
        {
            public ValueTask<System.Diagnostics.Process> BuildProcessAsync(string versionName, MLaunchOption launchOption, CancellationToken cancellationToken) =>
                ValueTask.FromException<System.Diagnostics.Process>(new InvalidOperationException("Stop after session"));
        }
    }

    private sealed class NoOpCrashMonitor : ILaunchCrashMonitor
    {
        public ILaunchCrashMonitorSession CreateSession(string minecraftDirectory, string instanceDirectory, string versionName) =>
            throw new NotSupportedException();
    }
}
