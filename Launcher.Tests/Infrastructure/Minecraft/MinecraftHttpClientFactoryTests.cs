/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Launcher.Infrastructure.Minecraft;
using Microsoft.Extensions.Logging;

namespace Launcher.Tests.Infrastructure.Minecraft;

public sealed class MinecraftHttpClientFactoryTests
{
    [Fact]
    public async Task ConnectionDiagnosticsRedactProxyEndpointAndPreserveRequests()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var logger = new ConnectionLogger();
            using var handler = Assert.IsType<SocketsHttpHandler>(MinecraftHttpClientFactory.CreateTransportHandler(logger, "MinecraftContent"));
            handler.Proxy = new WebProxy($"http://private-user:private-password@127.0.0.1:{port}");
            using var client = new HttpClient(handler);
            var server = Task.Run(async () =>
            {
                using var connection = await listener.AcceptTcpClientAsync();
                await using var stream = connection.GetStream();
                var buffer = new byte[4096];
                await stream.ReadAsync(buffer);
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK"));
            });

            Assert.Equal("OK", await client.GetStringAsync("http://maven.neoforged.net/example"));
            await server;
            var line = Assert.Single(logger.Messages, message => message.Contains("Download connection established."));
            Assert.Contains("MinecraftContent", line);
            Assert.Contains("ProxyOrUnknown", line);
            Assert.Contains("<redacted>", line);
            Assert.DoesNotContain("127.0.0.1", line);
            Assert.DoesNotContain("private-user", line);
            Assert.DoesNotContain("private-password", line);
            Assert.DoesNotContain(port.ToString(), line);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public void TransportBoundsConnectionLifetimeAndRetainsProxyAndManualRedirects()
    {
        using var handler = Assert.IsType<SocketsHttpHandler>(MinecraftHttpClientFactory.CreateTransportHandler());
        Assert.Equal(TimeSpan.FromSeconds(10), handler.ConnectTimeout);
        Assert.Equal(TimeSpan.FromMinutes(5), handler.PooledConnectionLifetime);
        Assert.Equal(TimeSpan.FromMinutes(2), handler.PooledConnectionIdleTimeout);
        Assert.True(handler.UseProxy);
        Assert.False(handler.AllowAutoRedirect);
        Assert.True(handler.EnableMultipleHttp2Connections);
        Assert.NotNull(handler.ConnectCallback);
    }

    [Fact]
    public async Task HappyEyeballsOrderCandidatesInterleavesFamiliesAndPrefersCachedSuccess()
    {
        var v6First = IPAddress.Parse("2606:4700::1");
        var v6Second = IPAddress.Parse("2606:4700::2");
        var v4First = IPAddress.Parse("104.18.22.35");
        var v4Second = IPAddress.Parse("104.18.23.35");
        var addresses = new[] { v6First, v6Second, v4First, v4Second };

        var connector = new HappyEyeballsConnector(
            resolveAddressesAsync: (_, _) => Task.FromResult(addresses),
            connectAddressAsync: (address, _, token) =>
            {
                if (address.Equals(v4First))
                    return Task.FromResult<Stream>(new TrackingStream());
                return Task.FromException<Stream>(new SocketException((int)SocketError.NetworkUnreachable));
            },
            attemptDelay: TimeSpan.FromMilliseconds(10));

        var initialOrder = connector.OrderCandidates("api.modrinth.com", 443, addresses);
        Assert.Equal([v6First, v4First, v6Second, v4Second], initialOrder);

        await using var stream = await connector.ConnectAsync(new DnsEndPoint("api.modrinth.com", 443), CancellationToken.None);
        Assert.IsType<TrackingStream>(stream);

        var cachedOrder = connector.OrderCandidates("api.modrinth.com", 443, addresses);
        Assert.Equal([v4First, v6First, v4Second, v6Second], cachedOrder);
    }

    [Fact]
    public void HappyEyeballsOrderCandidatesStartsWithSystemFirstFamilyWhenUncached()
    {
        var v4First = IPAddress.Parse("104.18.22.35");
        var v4Second = IPAddress.Parse("104.18.23.35");
        var v6First = IPAddress.Parse("2606:4700::1");
        var v6Second = IPAddress.Parse("2606:4700::2");

        var connector = new HappyEyeballsConnector();

        var ipv4FirstOrder = connector.OrderCandidates("ipv4-first.example", 443, [v4First, v4Second, v6First, v6Second]);
        Assert.Equal([v4First, v6First, v4Second, v6Second], ipv4FirstOrder);

        var ipv6FirstOrder = connector.OrderCandidates("ipv6-first.example", 443, [v6First, v6Second, v4First, v4Second]);
        Assert.Equal([v6First, v4First, v6Second, v4Second], ipv6FirstOrder);
    }

    [Fact]
    public async Task HappyEyeballsFallsBackWhenFirstCandidateStalls()
    {
        var blackholedV6 = IPAddress.Parse("2606:4700::6812:1623");
        var reachableV4 = IPAddress.Parse("104.18.22.35");
        var v6Canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var connector = new HappyEyeballsConnector(
            resolveAddressesAsync: (_, _) => Task.FromResult(new[] { blackholedV6, reachableV4 }),
            connectAddressAsync: async (address, _, token) =>
            {
                if (address.Equals(blackholedV6))
                {
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    }
                    catch (OperationCanceledException)
                    {
                        v6Canceled.TrySetResult();
                        throw;
                    }
                }

                return new TrackingStream();
            },
            attemptDelay: TimeSpan.FromMilliseconds(40));

        var stopwatch = Stopwatch.StartNew();
        await using var stream = await connector.ConnectAsync(new DnsEndPoint("api.modrinth.com", 443), CancellationToken.None);
        stopwatch.Stop();

        Assert.IsType<TrackingStream>(stream);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2));
        await v6Canceled.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task HappyEyeballsAdvancesImmediatelyWhenFirstCandidateFailsFast()
    {
        var refusedV6 = IPAddress.Parse("2606:4700::1");
        var reachableV4 = IPAddress.Parse("104.18.22.35");

        var connector = new HappyEyeballsConnector(
            resolveAddressesAsync: (_, _) => Task.FromResult(new[] { refusedV6, reachableV4 }),
            connectAddressAsync: (address, _, _) => address.Equals(refusedV6)
                ? Task.FromException<Stream>(new SocketException((int)SocketError.ConnectionRefused))
                : Task.FromResult<Stream>(new TrackingStream()),
            attemptDelay: TimeSpan.FromSeconds(5));

        var stopwatch = Stopwatch.StartNew();
        await using var stream = await connector.ConnectAsync(new DnsEndPoint("api.modrinth.com", 443), CancellationToken.None);
        stopwatch.Stop();

        Assert.IsType<TrackingStream>(stream);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task HappyEyeballsDisposesLosingConnectedStreamWhenAnotherCandidateWins()
    {
        var slowAddress = IPAddress.Parse("2606:4700::1");
        var fastAddress = IPAddress.Parse("104.18.22.35");
        var loserStream = new TrackingStream();
        var releaseLoser = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var connector = new HappyEyeballsConnector(
            resolveAddressesAsync: (_, _) => Task.FromResult(new[] { slowAddress, fastAddress }),
            connectAddressAsync: async (address, _, _) =>
            {
                if (address.Equals(slowAddress))
                {
                    await releaseLoser.Task;
                    return loserStream;
                }

                return new TrackingStream();
            },
            attemptDelay: TimeSpan.FromMilliseconds(20));

        await using var winner = await connector.ConnectAsync(new DnsEndPoint("api.modrinth.com", 443), CancellationToken.None);
        Assert.NotSame(loserStream, winner);

        releaseLoser.TrySetResult();
        await loserStream.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task ExecuteMetadataUsesGenericMessageForUnderlyingTransportTimeoutEvenWithShorterClientTimeout()
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            DownloadHttpDiagnostics.ExecuteMetadataAsync<string>(
                client,
                logger: null,
                resource: "TestMetadata",
                action: _ => Task.FromException<string>(
                    new TaskCanceledException("connect timed out", new TimeoutException("ConnectTimeout"))),
                callerToken: CancellationToken.None,
                timeout: TimeSpan.FromSeconds(30)));

        var timeout = Assert.IsType<TimeoutException>(exception.InnerException);
        Assert.Contains("underlying HTTP client or transport", timeout.Message);
        Assert.DoesNotContain("00:00:01", timeout.Message);
    }

    [Fact]
    public async Task ExecuteMetadataReportsBudgetWhenDeadlineTriggers()
    {
        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var budget = TimeSpan.FromMilliseconds(40);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            DownloadHttpDiagnostics.ExecuteMetadataAsync<string>(
                client,
                logger: null,
                resource: "TestMetadata",
                action: async token =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return string.Empty;
                },
                callerToken: CancellationToken.None,
                timeout: budget));

        var timeout = Assert.IsType<TimeoutException>(exception.InnerException);
        Assert.Contains(budget.ToString(), timeout.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransportUsesHttp11AcrossRedirectsForOrdinaryAndRangeRequests(bool useRange)
    {
        var calls = 0;
        using var client = new HttpClient(new Handler(request =>
        {
            Assert.Equal(HttpVersion.Version11, request.Version);
            Assert.Equal(HttpVersionPolicy.RequestVersionOrLower, request.VersionPolicy);
            Assert.Equal(useRange ? "bytes=0-99" : null, request.Headers.Range?.ToString());
            var response = new HttpResponseMessage(++calls == 1 ? HttpStatusCode.Found : HttpStatusCode.OK)
            {
                Version = HttpVersion.Version11,
                RequestMessage = request,
                Content = new StringContent("ok")
            };
            if (calls == 1) response.Headers.Location = new Uri("https://cdn.example.test/file");
            return response;
        }));
        var transport = new MinecraftDownloadTransport(client, new DownloadRetryOptions());
        await using var response = await transport.SendAsync(
            "https://example.test/file",
            CancellationToken.None,
            useRange ? request => request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 99) : null);
        Assert.Equal("cdn.example.test", response.FinalHost);
        Assert.Equal(HttpVersion.Version11, response.Response.Version);
        Assert.Equal("ok", await response.Response.Content.ReadAsStringAsync());
        Assert.Equal(2, calls);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(response(request));
    }

    private sealed class ConnectionLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    private sealed class TrackingStream : MemoryStream
    {
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            Disposed.TrySetResult();
        }

        public override ValueTask DisposeAsync()
        {
            Disposed.TrySetResult();
            return base.DisposeAsync();
        }
    }
}
