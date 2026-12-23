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

using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Launcher.Infrastructure.Network;

internal interface ISystemProxyConfigurationSource
{
    SystemProxyConfiguration ReadConfiguration();
}

internal enum WinHttpProxyResolveStatus
{
    ProxyFound,
    Direct,
    Failed
}

internal readonly record struct WinHttpProxyResolveResult(WinHttpProxyResolveStatus Status, Uri? ProxyUri);

internal interface IWinHttpProxyResolver : IDisposable
{
    WinHttpProxyResolveResult ResolvePac(string autoConfigUrl, Uri destination);
    WinHttpProxyResolveResult ResolveAutoDetect(Uri destination);
}

internal sealed class WinHttpSystemProxyReader : ISystemProxyConfigurationSource, IWinHttpProxyResolver
{
    private const uint WinHttpAccessTypeNoProxy = 1;
    private const uint WinHttpAutoProxyAutoDetect = 0x00000001;
    private const uint WinHttpAutoProxyConfigUrl = 0x00000002;
    private const uint WinHttpAutoDetectTypeDhcp = 0x00000001;
    private const uint WinHttpAutoDetectTypeDnsA = 0x00000002;
    private const uint WinHttpAccessTypeNamedProxy = 3;

    private readonly object sessionGate = new();
    private SafeWinHttpHandle? sessionHandle;
    private bool disposed;

    public SystemProxyConfiguration ReadConfiguration()
    {
        var envHttp = ReadEnvironmentVariable("HTTP_PROXY", "http_proxy");
        var envHttps = ReadEnvironmentVariable("HTTPS_PROXY", "https_proxy");
        var envAll = ReadEnvironmentVariable("ALL_PROXY", "all_proxy");
        var envNoProxy = ReadEnvironmentVariable("NO_PROXY", "no_proxy");

        if (!string.IsNullOrWhiteSpace(envHttp)
            || !string.IsNullOrWhiteSpace(envHttps)
            || !string.IsNullOrWhiteSpace(envAll))
        {
            return new SystemProxyConfiguration(
                EnvironmentHttpProxy: envHttp,
                EnvironmentHttpsProxy: envHttps,
                EnvironmentAllProxy: envAll,
                EnvironmentNoProxy: envNoProxy,
                AutoDetect: false,
                AutoConfigUrl: null,
                ManualProxy: null,
                ManualBypass: null);
        }

        if (!OperatingSystem.IsWindows())
            return SystemProxyConfiguration.Direct;

        var config = new WinHttpCurrentUserIeProxyConfig();
        try
        {
            if (!WinHttpGetIEProxyConfigForCurrentUser(ref config))
                return SystemProxyConfiguration.Direct;

            return new SystemProxyConfiguration(
                EnvironmentHttpProxy: null,
                EnvironmentHttpsProxy: null,
                EnvironmentAllProxy: null,
                EnvironmentNoProxy: null,
                AutoDetect: config.AutoDetect,
                AutoConfigUrl: ReadAndTrimUnicodePointer(config.AutoConfigUrl),
                ManualProxy: ReadAndTrimUnicodePointer(config.Proxy),
                ManualBypass: ReadAndTrimUnicodePointer(config.ProxyBypass));
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return SystemProxyConfiguration.Direct;
        }
        finally
        {
            FreeGlobalPointer(config.AutoConfigUrl);
            FreeGlobalPointer(config.Proxy);
            FreeGlobalPointer(config.ProxyBypass);
        }
    }

    public WinHttpProxyResolveResult ResolvePac(string autoConfigUrl, Uri destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(autoConfigUrl);
        ArgumentNullException.ThrowIfNull(destination);

        var options = new WinHttpAutoProxyOptions
        {
            Flags = WinHttpAutoProxyConfigUrl,
            AutoDetectFlags = 0,
            AutoConfigUrl = autoConfigUrl,
            AutoLogonIfChallenged = true
        };

        return ResolveCore(destination, ref options);
    }

    public WinHttpProxyResolveResult ResolveAutoDetect(Uri destination)
    {
        ArgumentNullException.ThrowIfNull(destination);

        var options = new WinHttpAutoProxyOptions
        {
            Flags = WinHttpAutoProxyAutoDetect,
            AutoDetectFlags = WinHttpAutoDetectTypeDhcp | WinHttpAutoDetectTypeDnsA,
            AutoConfigUrl = null,
            AutoLogonIfChallenged = true
        };

        return ResolveCore(destination, ref options);
    }

    private WinHttpProxyResolveResult ResolveCore(Uri destination, ref WinHttpAutoProxyOptions options)
    {
        if (!OperatingSystem.IsWindows())
            return new WinHttpProxyResolveResult(WinHttpProxyResolveStatus.Direct, null);

        var session = GetOrCreateSessionHandle();
        if (session is null || session.IsInvalid)
            return new WinHttpProxyResolveResult(WinHttpProxyResolveStatus.Failed, null);

        var proxyInfo = new WinHttpProxyInfo();
        var addedRef = false;
        try
        {
            session.DangerousAddRef(ref addedRef);
            if (!WinHttpGetProxyForUrl(session, destination.AbsoluteUri, ref options, out proxyInfo))
                return new WinHttpProxyResolveResult(WinHttpProxyResolveStatus.Failed, null);

            if (proxyInfo.AccessType != WinHttpAccessTypeNamedProxy)
                return new WinHttpProxyResolveResult(WinHttpProxyResolveStatus.Direct, null);

            var proxyString = ReadAndTrimUnicodePointer(proxyInfo.Proxy);
            var resolvedUri = SystemProxyRuleSet.ParseWinHttpProxyList(proxyString, destination.Scheme);
            return resolvedUri is not null
                ? new WinHttpProxyResolveResult(WinHttpProxyResolveStatus.ProxyFound, resolvedUri)
                : new WinHttpProxyResolveResult(WinHttpProxyResolveStatus.Direct, null);
        }
        catch (Exception exception) when (exception is ObjectDisposedException or DllNotFoundException or EntryPointNotFoundException)
        {
            return new WinHttpProxyResolveResult(WinHttpProxyResolveStatus.Failed, null);
        }
        finally
        {
            if (addedRef)
                session.DangerousRelease();
            FreeGlobalPointer(proxyInfo.Proxy);
            FreeGlobalPointer(proxyInfo.ProxyBypass);
        }
    }

    private SafeWinHttpHandle? GetOrCreateSessionHandle()
    {
        lock (sessionGate)
        {
            if (disposed)
                return null;

            if (sessionHandle is { IsInvalid: false, IsClosed: false })
                return sessionHandle;

            try
            {
                var created = WinHttpOpen(
                    "BlockHelm-Launcher",
                    WinHttpAccessTypeNoProxy,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    0);
                if (created.IsInvalid)
                {
                    created.Dispose();
                    return null;
                }

                sessionHandle = created;
                return sessionHandle;
            }
            catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
            {
                return null;
            }
        }
    }

    public void Dispose()
    {
        SafeWinHttpHandle? handleToDispose;
        lock (sessionGate)
        {
            if (disposed)
                return;

            disposed = true;
            handleToDispose = sessionHandle;
            sessionHandle = null;
        }

        handleToDispose?.Dispose();
    }

    private static string? ReadEnvironmentVariable(string upperName, string lowerName)
    {
        var value = Environment.GetEnvironmentVariable(upperName);
        if (!string.IsNullOrWhiteSpace(value))
            return value.Trim();

        value = Environment.GetEnvironmentVariable(lowerName);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string? ReadAndTrimUnicodePointer(IntPtr pointer)
    {
        if (pointer == IntPtr.Zero)
            return null;

        var value = Marshal.PtrToStringUni(pointer)?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static void FreeGlobalPointer(IntPtr pointer)
    {
        if (pointer != IntPtr.Zero)
            GlobalFree(pointer);
    }

    [DllImport("winhttp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WinHttpGetIEProxyConfigForCurrentUser(ref WinHttpCurrentUserIeProxyConfig proxyConfig);

    [DllImport("winhttp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeWinHttpHandle WinHttpOpen(
        string? agentW,
        uint accessType,
        IntPtr proxyW,
        IntPtr proxyBypassW,
        uint flags);

    [DllImport("winhttp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WinHttpGetProxyForUrl(
        SafeWinHttpHandle session,
        string url,
        ref WinHttpAutoProxyOptions autoProxyOptions,
        out WinHttpProxyInfo proxyInfo);

    [DllImport("winhttp.dll", SetLastError = true)]
    private static extern bool WinHttpCloseHandle(IntPtr internet);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinHttpCurrentUserIeProxyConfig
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool AutoDetect;
        public IntPtr AutoConfigUrl;
        public IntPtr Proxy;
        public IntPtr ProxyBypass;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinHttpAutoProxyOptions
    {
        public uint Flags;
        public uint AutoDetectFlags;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? AutoConfigUrl;
        public IntPtr Reserved;
        public uint ReservedLength;
        [MarshalAs(UnmanagedType.Bool)]
        public bool AutoLogonIfChallenged;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinHttpProxyInfo
    {
        public uint AccessType;
        public IntPtr Proxy;
        public IntPtr ProxyBypass;
    }

    private sealed class SafeWinHttpHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private SafeWinHttpHandle()
            : base(ownsHandle: true)
        {
        }

        protected override bool ReleaseHandle() => WinHttpCloseHandle(handle);
    }
}
