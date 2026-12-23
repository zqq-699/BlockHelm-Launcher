/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Launcher.Infrastructure.Network;

namespace Launcher.Tests.Infrastructure.Network;

public sealed class DynamicSystemWebProxyTests
{
    [Fact]
    public void AutoDetectFailurePreservesCooldownAcrossUnchangedRefreshAndResetsOnExplicitResetOrExpiry()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
        var source = new MutableConfigSource(new SystemProxyConfiguration(
            null, null, null, null,
            AutoDetect: true,
            AutoConfigUrl: null,
            ManualProxy: null,
            ManualBypass: null));
        var resolver = new FakeWinHttpProxyResolver
        {
            AutoDetectResult = new WinHttpProxyResolveResult(WinHttpProxyResolveStatus.Failed, null)
        };

        using var proxy = new DynamicSystemWebProxy(
            source,
            resolver,
            clock,
            autoDetectFailureCooldown: TimeSpan.FromMinutes(3));
        var target = new Uri("https://api.minecraftservices.com/entitlements/mcstore");

        Assert.Null(proxy.GetProxy(target));
        Assert.Equal(1, resolver.AutoDetectCalls);

        // 冷却期内不再重复触发 WPAD 自动探测。
        Assert.Null(proxy.GetProxy(target));
        Assert.Null(proxy.GetProxy(target));
        Assert.Equal(1, resolver.AutoDetectCalls);

        // 配置未变时的普通显式刷新（如点击启动游戏）必须保留 WPAD 失败冷却，避免重复阻塞。
        Assert.False(proxy.Refresh("GameLaunch"));
        Assert.Null(proxy.GetProxy(target));
        Assert.Equal(1, resolver.AutoDetectCalls);

        // 明确要求重置冷却（如网络地址变更）后会重新探测。
        Assert.False(proxy.Refresh("NetworkAddressChanged", resetAutoDetectCooldown: true));
        Assert.Null(proxy.GetProxy(target));
        Assert.Equal(2, resolver.AutoDetectCalls);

        // 超过冷却期后恢复探测。
        clock.Advance(TimeSpan.FromMinutes(4));
        resolver.AutoDetectResult = new WinHttpProxyResolveResult(
            WinHttpProxyResolveStatus.ProxyFound,
            new Uri("http://127.0.0.1:7890/"));
        Assert.Equal(new Uri("http://127.0.0.1:7890/"), proxy.GetProxy(target));
        Assert.Equal(3, resolver.AutoDetectCalls);
    }

    [Fact]
    public async Task ConcurrentAutoDetectProbesAreSingleFlightAndDoNotStampede()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
        var source = new MutableConfigSource(new SystemProxyConfiguration(
            null, null, null, null,
            AutoDetect: true,
            AutoConfigUrl: null,
            ManualProxy: null,
            ManualBypass: null));
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var resolver = new BlockingAutoDetectResolver(entered, release);
        using var proxy = new DynamicSystemWebProxy(
            source,
            resolver,
            clock,
            autoDetectFailureCooldown: TimeSpan.FromMinutes(3));
        var target = new Uri("https://api.minecraftservices.com/");

        var tasks = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => proxy.GetProxy(target)))
            .ToArray();

        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        // 短暂让其余线程进入竞争，再放行唯一探测。
        await Task.Delay(50);
        release.Set();

        var results = await Task.WhenAll(tasks);
        Assert.All(results, uri => Assert.Null(uri));
        Assert.Equal(1, resolver.AutoDetectCalls);
    }

    [Fact]
    public async Task ConcurrentEnsureUpToDateRefreshesOnlyOncePerPendingFlag()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var source = new BlockingRefreshConfigSource(SystemProxyConfiguration.Direct, entered, release);
        var resolver = new FakeWinHttpProxyResolver();
        using var proxy = new DynamicSystemWebProxy(source, resolver);

        // 构造函数读取过 1 次；现在开启阻塞模式并标记待刷新。
        source.BlockNextRead = true;
        source.Current = CreateManualConfig("127.0.0.1:7890");
        proxy.MarkRefreshPending();
        var target = new Uri("https://api.minecraftservices.com/");

        var tasks = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => proxy.GetProxy(target)))
            .ToArray();

        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        await Task.Delay(50);
        release.Set();

        var results = await Task.WhenAll(tasks);
        Assert.All(results, uri => Assert.Equal(new Uri("http://127.0.0.1:7890/"), uri));
        // 初始构造 1 次 + 并发待刷新合并为 1 次 = 总计 2 次。
        Assert.Equal(2, source.ReadCount);
    }

    [Fact]
    public void ManualProxyWithWindowsDefaultAutoDetectDoesNotTriggerWpadProbe()
    {
        var source = new MutableConfigSource(new SystemProxyConfiguration(
            null, null, null, null,
            AutoDetect: true,
            AutoConfigUrl: null,
            ManualProxy: "127.0.0.1:7890",
            ManualBypass: "localhost;<local>"));
        var resolver = new FakeWinHttpProxyResolver();

        using var proxy = new DynamicSystemWebProxy(source, resolver);

        Assert.Equal(
            new Uri("http://127.0.0.1:7890/"),
            proxy.GetProxy(new Uri("https://api.minecraftservices.com/")));
        Assert.Equal(0, resolver.AutoDetectCalls);
        Assert.Equal(0, resolver.PacCalls);
    }

    [Fact]
    public void PacFallsBackToManualProxyOnlyWhenPacResolutionFails()
    {
        var source = new MutableConfigSource(new SystemProxyConfiguration(
            null, null, null, null,
            AutoDetect: false,
            AutoConfigUrl: "http://127.0.0.1:7890/pac",
            ManualProxy: "127.0.0.1:8888",
            ManualBypass: null));
        var resolver = new FakeWinHttpProxyResolver
        {
            PacResult = new WinHttpProxyResolveResult(WinHttpProxyResolveStatus.Direct, null)
        };
        using var proxy = new DynamicSystemWebProxy(source, resolver);
        var target = new Uri("https://api.minecraftservices.com/");

        // PAC 显式返回 DIRECT 时，不应回退到手动代理。
        Assert.Null(proxy.GetProxy(target));

        // PAC 脚本拉取/执行失败时，回退到手动代理。
        resolver.PacResult = new WinHttpProxyResolveResult(WinHttpProxyResolveStatus.Failed, null);
        Assert.Equal(new Uri("http://127.0.0.1:8888/"), proxy.GetProxy(target));
    }

    [Fact]
    public async Task SingleHttpClientSwitchesBetweenProxyAStoppedDirectAndProxyB()
    {
        using var originServer = LocalEchoHttpServer.Start("DIRECT");
        var proxyAServer = LocalEchoHttpServer.Start("PROXY-A");
        using var proxyBServer = LocalEchoHttpServer.Start("PROXY-B");

        var source = new MutableConfigSource(CreateManualConfig($"127.0.0.1:{proxyAServer.Port}"));
        var resolver = new FakeWinHttpProxyResolver();
        using var dynamicProxy = new DynamicSystemWebProxy(source, resolver);

        using var handler = new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = dynamicProxy,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

        // 阶段 1：开启代理 A 启动，命中代理 A。
        var first = await client.GetStringAsync($"http://127.0.0.1:{originServer.Port}/step1");
        Assert.Equal("PROXY-A", first);
        Assert.Equal(1, proxyAServer.HitCount);
        Assert.Equal(0, originServer.HitCount);

        // 阶段 2：关闭代理 A 端口并清除系统代理，刷新后同一个 HttpClient 直连成功。
        proxyAServer.Dispose();
        source.Current = SystemProxyConfiguration.Direct;
        Assert.True(dynamicProxy.Refresh("GameLaunch"));

        var second = await client.GetStringAsync($"http://127.0.0.1:{originServer.Port}/step2");
        Assert.Equal("DIRECT", second);
        Assert.Equal(1, originServer.HitCount);

        // 阶段 3：反向场景——再次开启代理 B（新端口），刷新后同一个 HttpClient 切到代理 B。
        source.Current = CreateManualConfig($"127.0.0.1:{proxyBServer.Port}");
        Assert.True(dynamicProxy.Refresh("GameLaunch"));

        var third = await client.GetStringAsync($"http://127.0.0.1:{originServer.Port}/step3");
        Assert.Equal("PROXY-B", third);
        Assert.Equal(1, proxyBServer.HitCount);
    }

    private static SystemProxyConfiguration CreateManualConfig(string manualProxy) => new(
        EnvironmentHttpProxy: null,
        EnvironmentHttpsProxy: null,
        EnvironmentAllProxy: null,
        EnvironmentNoProxy: null,
        AutoDetect: false,
        AutoConfigUrl: null,
        ManualProxy: manualProxy,
        ManualBypass: null);

    private sealed class MutableConfigSource(SystemProxyConfiguration initial) : ISystemProxyConfigurationSource
    {
        public SystemProxyConfiguration Current { get; set; } = initial;
        public SystemProxyConfiguration ReadConfiguration() => Current;
    }

    private sealed class BlockingRefreshConfigSource(
        SystemProxyConfiguration initial,
        ManualResetEventSlim entered,
        ManualResetEventSlim release) : ISystemProxyConfigurationSource
    {
        private int readCount;
        public SystemProxyConfiguration Current { get; set; } = initial;
        public bool BlockNextRead { get; set; }
        public int ReadCount => Volatile.Read(ref readCount);

        public SystemProxyConfiguration ReadConfiguration()
        {
            Interlocked.Increment(ref readCount);
            if (BlockNextRead)
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            }

            return Current;
        }
    }

    private sealed class BlockingAutoDetectResolver(
        ManualResetEventSlim entered,
        ManualResetEventSlim release) : IWinHttpProxyResolver
    {
        private int autoDetectCalls;
        public int AutoDetectCalls => Volatile.Read(ref autoDetectCalls);

        public WinHttpProxyResolveResult ResolvePac(string autoConfigUrl, Uri destination) =>
            new(WinHttpProxyResolveStatus.Direct, null);

        public WinHttpProxyResolveResult ResolveAutoDetect(Uri destination)
        {
            Interlocked.Increment(ref autoDetectCalls);
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            return new WinHttpProxyResolveResult(WinHttpProxyResolveStatus.Failed, null);
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakeWinHttpProxyResolver : IWinHttpProxyResolver
    {
        public int PacCalls { get; private set; }
        public int AutoDetectCalls { get; private set; }
        public WinHttpProxyResolveResult PacResult { get; set; } = new(WinHttpProxyResolveStatus.Direct, null);
        public WinHttpProxyResolveResult AutoDetectResult { get; set; } = new(WinHttpProxyResolveStatus.Direct, null);

        public WinHttpProxyResolveResult ResolvePac(string autoConfigUrl, Uri destination)
        {
            PacCalls++;
            return PacResult;
        }

        public WinHttpProxyResolveResult ResolveAutoDetect(Uri destination)
        {
            AutoDetectCalls++;
            return AutoDetectResult;
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan delta) => now += delta;
    }

    private sealed class LocalEchoHttpServer : IDisposable
    {
        private readonly TcpListener listener;
        private readonly string responseBody;
        private int hitCount;

        private LocalEchoHttpServer(TcpListener listener, string responseBody)
        {
            this.listener = listener;
            this.responseBody = responseBody;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _ = AcceptLoopAsync();
        }

        public int Port { get; }
        public int HitCount => Volatile.Read(ref hitCount);

        public static LocalEchoHttpServer Start(string responseBody)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return new LocalEchoHttpServer(listener, responseBody);
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (true)
                {
                    var tcpClient = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    Interlocked.Increment(ref hitCount);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using (tcpClient)
                            await using (var stream = tcpClient.GetStream())
                            {
                                var buffer = new byte[4096];
                                _ = await stream.ReadAsync(buffer).ConfigureAwait(false);
                                var bodyBytes = Encoding.UTF8.GetBytes(responseBody);
                                var header = $"HTTP/1.1 200 OK\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
                                await stream.WriteAsync(Encoding.ASCII.GetBytes(header)).ConfigureAwait(false);
                                await stream.WriteAsync(bodyBytes).ConfigureAwait(false);
                                await stream.FlushAsync().ConfigureAwait(false);
                            }
                        }
                        catch
                        {
                        }
                    });
                }
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            listener.Stop();
        }
    }
}
