/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Net;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Minecraft;

internal static class DownloadConnectionDiagnostics
{
    private static readonly TimeSpan DnsDiagnosticTimeout = TimeSpan.FromMilliseconds(500);

    public static async ValueTask<Stream> ConnectAsync(
        SocketsHttpConnectionContext context, ILogger? logger, string? purpose, CancellationToken cancellationToken)
    {
        var endpoint = context.DnsEndPoint;
        var requestHost = context.InitialRequestMessage.RequestUri?.IdnHost;
        var direct = requestHost is not null && string.Equals(requestHost, endpoint.Host, StringComparison.OrdinalIgnoreCase);
        var relevant = IsDiagnosticHost(endpoint.Host) || requestHost is not null && IsDiagnosticHost(requestHost);
        try
        {
            Stream stream;
            if (direct)
            {
                stream = await HappyEyeballsConnector.Shared.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
                    stream = new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }

            if (relevant && logger is not null && logger.IsEnabled(LogLevel.Debug))
            {
                var remote = (stream as NetworkStream)?.Socket.RemoteEndPoint as IPEndPoint;
                logger.LogDebug("Download connection established. ConnectionPurpose={ConnectionPurpose} TargetHost={TargetHost} Route={Route} RemoteAddress={RemoteAddress} RemotePort={RemotePort} AddressFamily={AddressFamily}",
                    purpose, requestHost, direct ? "Direct" : "ProxyOrUnknown",
                    direct ? remote?.Address.ToString() : "<redacted>", direct ? remote?.Port : null,
                    direct ? remote?.AddressFamily.ToString() : null);
            }
            return stream;
        }
        catch (Exception exception)
        {
            if ((relevant || string.Equals(purpose, "ResourceCatalog", StringComparison.Ordinal))
                && logger is not null
                && logger.IsEnabled(LogLevel.Debug)
                && exception is SocketException or OperationCanceledException)
            {
                var candidates = direct && !cancellationToken.IsCancellationRequested
                    ? await ResolveCandidatesAsync(endpoint.Host).ConfigureAwait(false)
                    : [];
                logger.LogDebug("Download connection failed. ConnectionPurpose={ConnectionPurpose} TargetHost={TargetHost} Route={Route} TargetPort={TargetPort} DnsCandidatesAfterFailure={DnsCandidatesAfterFailure} ActualFailedAddress={ActualFailedAddress} SocketError={SocketError}",
                    purpose, requestHost, direct ? "Direct" : "ProxyOrUnknown", direct ? endpoint.Port : null,
                    candidates, "Unknown", (exception as SocketException)?.SocketErrorCode.ToString());
            }
            throw;
        }
    }

    private static bool IsDiagnosticHost(string host) =>
        string.Equals(host, "chinanet.mirrors.ustc.edu.cn", StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, "maven.neoforged.net", StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, "api.modrinth.com", StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, "api.curseforge.com", StringComparison.OrdinalIgnoreCase);

    private static async Task<string[]> ResolveCandidatesAsync(string host)
    {
        try
        {
            using var timeout = new CancellationTokenSource(DnsDiagnosticTimeout);
            var addresses = await Dns.GetHostAddressesAsync(host, timeout.Token).ConfigureAwait(false);
            return addresses.Select(address => $"{address} ({address.AddressFamily})").ToArray();
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException or ArgumentException)
        {
            return [];
        }
    }
}
