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

namespace Launcher.Application.Services;

/// <summary>
/// 刷新启动器当前的网络与系统代理环境，使代理切换或网络拓扑变化在无需重启的情况下生效。
/// </summary>
public interface INetworkEnvironmentRefreshService
{
    /// <summary>
    /// 主动重新读取当前系统代理配置并联动失效相关网络缓存。
    /// </summary>
    /// <param name="reason">用于诊断日志的触发原因标识。</param>
    /// <returns>若检测到代理配置或网络拓扑发生变化则返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
    bool Refresh(string reason);
}
