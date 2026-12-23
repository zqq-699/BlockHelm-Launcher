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
using Microsoft.Identity.Client;

namespace Launcher.Infrastructure.Network;

/// <summary>
/// 统一管理 Microsoft 认证链路（MSAL、XboxAuthNet/CmlLib、Minecraft Entitlements）使用的
/// <see cref="HttpClient"/>，支持在代理或网络拓扑变化后按代次安全轮转，
/// 不立即释放旧实例以免中断并发中的在途请求。
/// </summary>
internal sealed class AuthHttpClientProvider : IMsalHttpClientFactory
{
    internal static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(30);

    private readonly Func<HttpClient> clientFactory;
    private readonly object rotationGate = new();
    private volatile HttpClient currentClient;
    private long generation;

    public AuthHttpClientProvider()
        : this(CreateDefaultClient)
    {
    }

    internal AuthHttpClientProvider(Func<HttpClient> clientFactory)
    {
        this.clientFactory = clientFactory ?? throw new ArgumentNullException(nameof(clientFactory));
        currentClient = this.clientFactory();
        generation = 1;
    }

    public long Generation => Volatile.Read(ref generation);

    public HttpClient GetClient() => currentClient;

    HttpClient IMsalHttpClientFactory.GetHttpClient() => GetClient();

    /// <summary>
    /// 递增代次并切换到新的 <see cref="HttpClient"/>。旧实例不立即 <c>Dispose</c>，
    /// 交由有限空闲超时与 GC 自然回收，避免打断并发在途请求。
    /// </summary>
    public long Rotate()
    {
        lock (rotationGate)
        {
            currentClient = clientFactory();
            return Interlocked.Increment(ref generation);
        }
    }

    private static HttpClient CreateDefaultClient() =>
        NetworkHttpClientFactory.CreateApiClient(DefaultRequestTimeout);
}
