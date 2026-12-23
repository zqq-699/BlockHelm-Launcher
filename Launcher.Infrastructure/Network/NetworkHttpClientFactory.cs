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

using System.Net.Http;

namespace Launcher.Infrastructure.Network;

/// <summary>
/// 统一构造面向账户、资料、更新等常规 API 的 <see cref="HttpClient"/>，
/// 使用有限的 <c>PooledConnectionLifetime</c> 与 <c>PooledConnectionIdleTimeout</c>
/// 防止 DNS/TUN/代理切换后无限期复用陈旧连接。
/// </summary>
internal static class NetworkHttpClientFactory
{
    internal static readonly TimeSpan DefaultPooledConnectionLifetime = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan DefaultPooledConnectionIdleTimeout = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(15);

    public static SocketsHttpHandler CreateApiHandler(
        bool allowAutoRedirect = true,
        TimeSpan? connectTimeout = null)
    {
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = allowAutoRedirect,
            UseProxy = true,
            ConnectTimeout = connectTimeout ?? DefaultConnectTimeout,
            PooledConnectionLifetime = DefaultPooledConnectionLifetime,
            PooledConnectionIdleTimeout = DefaultPooledConnectionIdleTimeout
        };
    }

    public static HttpClient CreateApiClient(
        TimeSpan timeout,
        bool allowAutoRedirect = true,
        TimeSpan? connectTimeout = null)
    {
        return LauncherHttpUserAgent.Apply(new HttpClient(CreateApiHandler(allowAutoRedirect, connectTimeout))
        {
            Timeout = timeout
        });
    }
}
