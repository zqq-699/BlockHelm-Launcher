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

using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace Launcher.Infrastructure.Minecraft;

/// <summary>
/// Implements RFC 8305 Happy Eyeballs staggered TCP connection racing so blackholed IPv6
/// routes fall back rapidly to IPv4 instead of exhausting the full connect timeout.
/// </summary>
internal sealed class HappyEyeballsConnector
{
    internal static readonly TimeSpan DefaultAttemptDelay = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan DefaultSuccessCacheDuration = TimeSpan.FromMinutes(10);
    private const int MaxCacheEntries = 256;

    public static HappyEyeballsConnector Shared { get; } = new();

    private readonly Func<string, CancellationToken, Task<IPAddress[]>> resolveAddressesAsync;
    private readonly Func<IPAddress, int, CancellationToken, Task<Stream>> connectAddressAsync;
    private readonly TimeSpan attemptDelay;
    private readonly TimeSpan successCacheDuration;
    private readonly Func<DateTimeOffset> utcNow;
    private readonly ConcurrentDictionary<EndpointCacheKey, CachedAddress> recentSuccessCache = new();

    public HappyEyeballsConnector(
        Func<string, CancellationToken, Task<IPAddress[]>>? resolveAddressesAsync = null,
        Func<IPAddress, int, CancellationToken, Task<Stream>>? connectAddressAsync = null,
        TimeSpan? attemptDelay = null,
        TimeSpan? successCacheDuration = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        this.resolveAddressesAsync = resolveAddressesAsync ?? ResolveSystemDnsAsync;
        this.connectAddressAsync = connectAddressAsync ?? ConnectTcpAddressAsync;
        this.attemptDelay = attemptDelay is { } delay && delay >= TimeSpan.Zero ? delay : DefaultAttemptDelay;
        this.successCacheDuration = successCacheDuration is { } ttl && ttl > TimeSpan.Zero ? ttl : DefaultSuccessCacheDuration;
        this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    internal void ClearCache() => recentSuccessCache.Clear();

    public async ValueTask<Stream> ConnectAsync(DnsEndPoint endpoint, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        if (IPAddress.TryParse(endpoint.Host, out var literalAddress))
            return await connectAddressAsync(literalAddress, endpoint.Port, cancellationToken).ConfigureAwait(false);

        var resolvedAddresses = await resolveAddressesAsync(endpoint.Host, cancellationToken).ConfigureAwait(false);
        var distinctAddresses = Deduplicate(resolvedAddresses);
        if (distinctAddresses.Length == 0)
            throw new SocketException((int)SocketError.HostNotFound);

        if (distinctAddresses.Length == 1)
        {
            var singleStream = await connectAddressAsync(distinctAddresses[0], endpoint.Port, cancellationToken)
                .ConfigureAwait(false);
            RecordSuccess(endpoint.Host, endpoint.Port, distinctAddresses[0]);
            return singleStream;
        }

        var orderedAddresses = OrderCandidates(endpoint.Host, endpoint.Port, distinctAddresses);
        return await RaceConnectionsAsync(endpoint.Host, endpoint.Port, orderedAddresses, cancellationToken)
            .ConfigureAwait(false);
    }

    internal IPAddress[] OrderCandidates(string host, int port, IReadOnlyList<IPAddress> addresses)
    {
        var preferredAddress = TryGetCachedAddress(host, port);
        var ipv6 = new List<IPAddress>();
        var ipv4 = new List<IPAddress>();
        var others = new List<IPAddress>();

        foreach (var address in addresses)
        {
            if (preferredAddress is not null && address.Equals(preferredAddress))
                continue;

            switch (address.AddressFamily)
            {
                case AddressFamily.InterNetworkV6:
                    ipv6.Add(address);
                    break;
                case AddressFamily.InterNetwork:
                    ipv4.Add(address);
                    break;
                default:
                    others.Add(address);
                    break;
            }
        }

        var ordered = new List<IPAddress>(addresses.Count);
        bool preferIpv4Next;
        if (preferredAddress is not null && addresses.Any(address => address.Equals(preferredAddress)))
        {
            ordered.Add(preferredAddress);
            // If the cached preferred address is IPv6, follow with IPv4 next (and vice versa).
            preferIpv4Next = preferredAddress.AddressFamily == AddressFamily.InterNetworkV6;
        }
        else
        {
            // Follow RFC 8305: start with the first address family returned by the system resolver,
            // then interleave the other family so IPv4-first hosts never incur a 250ms penalty.
            var firstSystemFamily = addresses
                .FirstOrDefault(address => address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                ?.AddressFamily;
            preferIpv4Next = firstSystemFamily == AddressFamily.InterNetwork;
        }

        var v6Index = 0;
        var v4Index = 0;
        while (v6Index < ipv6.Count || v4Index < ipv4.Count)
        {
            if (preferIpv4Next)
            {
                if (v4Index < ipv4.Count)
                    ordered.Add(ipv4[v4Index++]);
                if (v6Index < ipv6.Count)
                    ordered.Add(ipv6[v6Index++]);
            }
            else
            {
                if (v6Index < ipv6.Count)
                    ordered.Add(ipv6[v6Index++]);
                if (v4Index < ipv4.Count)
                    ordered.Add(ipv4[v4Index++]);
            }
        }

        ordered.AddRange(others);
        return ordered.ToArray();
    }

    private async Task<Stream> RaceConnectionsAsync(
        string host,
        int port,
        IPAddress[] candidates,
        CancellationToken cancellationToken)
    {
        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var raceToken = linkedCts.Token;

        var activeTasks = new List<Task<AttemptResult>>(candidates.Length);
        var nextIndex = 0;
        Exception? lastFailure = null;
        var cleanupDispatched = false;

        try
        {
            while (nextIndex < candidates.Length || activeTasks.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (nextIndex < candidates.Length)
                {
                    var candidate = candidates[nextIndex++];
                    activeTasks.Add(StartAttemptAsync(candidate, port, raceToken));
                }

                // Wait for either any in-flight attempt to finish or the stagger delay to elapse
                // so we can launch the next candidate. If an attempt fails fast, we do not wait
                // out the rest of the delay before starting the next candidate.
                while (activeTasks.Count > 0)
                {
                    Task<AttemptResult>? completedAttempt = null;
                    if (nextIndex < candidates.Length && attemptDelay > TimeSpan.Zero)
                    {
                        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(raceToken);
                        var delayTask = Task.Delay(attemptDelay, delayCts.Token);
                        var anyAttemptTask = Task.WhenAny(activeTasks);
                        var completed = await Task.WhenAny(anyAttemptTask, delayTask).ConfigureAwait(false);
                        if (ReferenceEquals(completed, delayTask))
                        {
                            // Stagger delay elapsed; launch the next candidate.
                            break;
                        }

                        delayCts.Cancel();
                        completedAttempt = await anyAttemptTask.ConfigureAwait(false);
                    }
                    else if (nextIndex < candidates.Length)
                    {
                        // Zero delay: start all remaining candidates immediately.
                        break;
                    }
                    else
                    {
                        completedAttempt = await Task.WhenAny(activeTasks).WaitAsync(cancellationToken).ConfigureAwait(false);
                    }

                    activeTasks.Remove(completedAttempt);
                    var outcome = await completedAttempt.ConfigureAwait(false);
                    if (outcome.Stream is not null)
                    {
                        RecordSuccess(host, port, outcome.Address);
                        cleanupDispatched = true;
                        CancelAndCleanupRemainingAttempts(activeTasks, linkedCts);
                        return outcome.Stream;
                    }

                    if (outcome.Exception is not null
                        && (lastFailure is null || outcome.Exception is SocketException))
                    {
                        lastFailure = outcome.Exception;
                    }

                    // An attempt failed: if more candidates remain, launch the next one immediately.
                    if (nextIndex < candidates.Length)
                        break;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw lastFailure ?? new SocketException((int)SocketError.NotConnected);
        }
        finally
        {
            if (!cleanupDispatched)
                CancelAndCleanupRemainingAttempts(activeTasks, linkedCts);
        }
    }

    private async Task<AttemptResult> StartAttemptAsync(IPAddress address, int port, CancellationToken cancellationToken)
    {
        try
        {
            var stream = await connectAddressAsync(address, port, cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                await DisposeStreamQuietlyAsync(stream).ConfigureAwait(false);
                return new AttemptResult(address, null, null);
            }

            return new AttemptResult(address, stream, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new AttemptResult(address, null, null);
        }
        catch (Exception exception)
        {
            return new AttemptResult(address, null, exception);
        }
    }

    private static void CancelAndCleanupRemainingAttempts(
        List<Task<AttemptResult>> remainingTasks,
        CancellationTokenSource linkedCts)
    {
        try
        {
            linkedCts.Cancel();
        }
        catch
        {
        }

        if (remainingTasks.Count == 0)
        {
            linkedCts.Dispose();
            return;
        }

        var snapshot = remainingTasks.ToArray();
        foreach (var task in snapshot)
        {
            if (task.IsCompletedSuccessfully)
            {
                if (task.Result.Stream is { } stream)
                    _ = DisposeStreamQuietlyAsync(stream);
            }
            else
            {
                _ = task.ContinueWith(static completed =>
                {
                    if (completed.IsCompletedSuccessfully && completed.Result.Stream is { } stream)
                        _ = DisposeStreamQuietlyAsync(stream);
                    else if (completed.IsFaulted)
                        _ = completed.Exception;
                }, TaskScheduler.Default);
            }
        }

        _ = Task.WhenAll(snapshot).ContinueWith(
            static (_, state) => ((CancellationTokenSource)state!).Dispose(),
            linkedCts,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static async Task DisposeStreamQuietlyAsync(Stream stream)
    {
        try
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private IPAddress? TryGetCachedAddress(string host, int port)
    {
        var key = new EndpointCacheKey(host, port);
        if (!recentSuccessCache.TryGetValue(key, out var cached))
            return null;

        if (utcNow() - cached.SucceededAtUtc <= successCacheDuration)
            return cached.Address;

        recentSuccessCache.TryRemove(key, out _);
        return null;
    }

    private void RecordSuccess(string host, int port, IPAddress address)
    {
        var now = utcNow();
        if (recentSuccessCache.Count >= MaxCacheEntries)
        {
            foreach (var entry in recentSuccessCache)
            {
                if (now - entry.Value.SucceededAtUtc > successCacheDuration)
                    recentSuccessCache.TryRemove(entry.Key, out _);
            }

            if (recentSuccessCache.Count >= MaxCacheEntries)
                recentSuccessCache.Clear();
        }

        recentSuccessCache[new EndpointCacheKey(host, port)] = new CachedAddress(address, now);
    }

    private static IPAddress[] Deduplicate(IPAddress[] addresses)
    {
        if (addresses.Length <= 1)
            return addresses;

        var seen = new HashSet<IPAddress>();
        var result = new List<IPAddress>(addresses.Length);
        foreach (var address in addresses)
        {
            if (seen.Add(address))
                result.Add(address);
        }

        return result.ToArray();
    }

    private static Task<IPAddress[]> ResolveSystemDnsAsync(string host, CancellationToken cancellationToken) =>
        Dns.GetHostAddressesAsync(host, cancellationToken);

    private static async Task<Stream> ConnectTcpAddressAsync(IPAddress address, int port, CancellationToken cancellationToken)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true
        };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private readonly record struct EndpointCacheKey(string Host, int Port)
    {
        public bool Equals(EndpointCacheKey other) =>
            Port == other.Port && string.Equals(Host, other.Host, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(Host), Port);
    }

    private readonly record struct CachedAddress(IPAddress Address, DateTimeOffset SucceededAtUtc);

    private readonly record struct AttemptResult(IPAddress Address, Stream? Stream, Exception? Exception);
}
